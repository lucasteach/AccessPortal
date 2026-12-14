# Manuel technique et d'exploitation — Guichet des accès

**Version :** 3.0 (.NET 10 / Blazor Interactive Server / IIS & Docker Linux / Multi-BD HA / AD LDAPS / Entra ID & OIDC PKCE)  
**Public cible :** Administrateurs systèmes (IIS/Linux/Docker/AD), Équipe Sécurité, Développeurs

---

## 1. Architecture technique

L'application suit une architecture en couches propres (`Guichet.Acces.slnx`) sur **.NET 10** :

- **`Guichet.Acces.Domain`** : entités métier (`AccessRequest`, états, règles de domaine).
- **`Guichet.Acces.Application`** : cas d'usage (`ApprovalService`, `AccessProvisioningService`, `MembershipService`, `BulkImportService`, `MembershipExpirationService`, `EntraGovernanceService`, contrats `IAuditLog`, `IBackupService`, `IEntraGraphConnector`, `ISiemEmitter`).
- **`Guichet.Acces.Infrastructure`** :
  - **Annuaire Active Directory sur site :** `LdapDirectoryGroupReader` (pagination, `member;range`, comptage `range=0-0`, `managedBy`) et `LdapDirectoryMembershipWriter` (LDAPS :636, gMSA, contrôle `allowedAttributesEffective`).
  - **Microsoft Entra ID :** `EntraTokenProvider` (OAuth 2.0 `client_credentials` par certificat X.509 `RS256` ou `client_secret`), `GraphEntraConnector` (Microsoft Graph v1.0), `DemoEntraConnector`, `CompositeSiemEmitter` (fichiers JSONL + webhook HTTP JSON).
  - **Persistance (Multi-BD et HA) :** **SQLite WAL** (`App_Data/guichet.db`, `PRAGMA busy_timeout = 5000` par connexion, transactions `BEGIN IMMEDIATE` pour l'audit, triggers d'immuabilité `audit_entries`, sauvegardes `VACUUM INTO` + `PRAGMA integrity_check`), **PostgreSQL** (`Npgsql`, `pg_advisory_xact_lock`, triggers PL/pgSQL d'immuabilité) et **SQL Server** (`sp_getapplock`, `HOLDLOCK`, triggers T-SQL d'immuabilité), sélectionnés via `Guichet:Storage:Provider` et `ConnectionStrings:Guichet`. Les baux distribués (`IDistributedLeaseStore` / `distributed_leases`) et clés DataProtection partagées (`data_protection_keys`) permettent l'exécution multi-nœuds actif-actif.
- **`Guichet.Acces.Web`** : interface **Blazor Interactive Server** (trilingue **FR / EN / ES** avec marque blanche partagée multi-nœuds), hébergement IIS in-process ou conteneur Docker Linux non privilégié, authentification duale (**WIA/Kerberos** avec `useAppPoolCredentials="true"` par défaut + **OIDC / Entra ID PKCE** opt-in via `/connexion/oidc`), `SecurityHeadersMiddleware`, limitation de débit, `RollingFileLoggerProvider`, `DisplayClock` (`Guichet:TimeZone`), clés DataProtection en base partagée ou chiffrées DPAPI, 5 `BackgroundService` coordonnés par bail distribué (`ProvisioningWorker`, `MembershipExpirationWorker`, `NotificationWorker`, `BackupWorker`, `RecertificationWorker`).

---

## 2. Prérequis d'hébergement et sécurité

### 2.1 Serveur IIS (Windows Server 2022/2025)
- **.NET 10 Hosting Bundle** installé (`Microsoft.AspNetCore.App 10.0.x`).
- **Site IIS** : liaison **HTTPS** avec certificat TLS interne, redirection HTTP → HTTPS, pool d'applications en **No Managed Code**. Conserver **`maxProcesses = 1`** en mode mono-instance **SQLite** ; le déploiement multi-nœuds actif-actif (plusieurs réplicas IIS ou conteneurs Docker Linux) est pris en charge avec **PostgreSQL** ou **SQL Server**, les baux distribués (`distributed_leases`) et le stockage partagé des clés DataProtection (`Guichet:DataProtection:StorageMode = Auto` ou `Database`).
- **Compte de service gMSA :** pool IIS exécuté sous `DOMAINE\gMSA-Guichet$`, SPN `HTTP/<fqdn>` enregistré sur le gMSA, **`useAppPoolCredentials="true"`** dans `web.config` (indispensable pour Kerberos), droits NTFS `Modifier` sur `App_Data\` (couvre `guichet.db`, `backups\`, `logs\`, `keys\`, `siem\`).
- **Délégation AD au moindre privilège :** ACE `WriteProperty` limitée à l'attribut `member` uniquement sur les OU cibles (aucun privilège Domain Admin).
- **GPO postes clients (WIA transparent Edge) :** `AuthServerAllowlist` et `AuthNegotiateDelegateAllowlist` contenant le FQDN HTTPS, plus zone Intranet (`ZoneMapKey = 1`).

### 2.2 Durcissement applicatif intégré
- **Authentification :** le mode par défaut reste **Windows** (WIA/Kerberos). Le mode **OIDC / Entra ID SSO** opt-in (`Guichet:Authentication:Mode=Oidc`, `Oidc:Enabled=true`, Authorization Code + PKCE obligatoire, `/connexion/oidc` et `/deconnexion/oidc` protégés contre les redirections ouvertes) échoue de manière fermée au démarrage si `Authority` (HTTPS), `ClientId` ou `RequireHttpsMetadata` (hors `Development`) sont invalides. `Authentication:Mode=Test` et `SeedDemoData=true` sont bloqués au démarrage hors environnement `Development`. `appsettings.json` ne contient aucun compte de démonstration.
- **RBAC :** attribution recommandée via groupes de sécurité AD ou revendications OIDC `groups`/`roles` dans `Guichet:RoleGroups` (`Demandeur`, `Approbateur`, `Proprietaire`, `Auditeur`) ; `Guichet:Users` reste supporté avec rechargement à chaud. Politiques : `GuichetUser` (`/`, `/tableau-de-bord`, `/demandes` pour les groupes AD, `/notifications`, `/roles-entra` pour les rôles PIM et paquets d'accès Entra ID, `/branding/logo`, `/branding/logo-dark`), `GuichetGovernance` (`/approbations`, `/expirations`, `/groupes`, `/revues-acces`, `/revues-acces/{id}/export.csv`, `/administration`), `GuichetOwner` (`/imports`), `GuichetAuditor` (`/audit`, `/audit/export.csv`, `/compliance/dossier.zip`). Les refus pour utilisateurs authentifiés redirigent vers `/acces-refuse` (`302`) sur les pages UI et renvoient directement `403 Forbidden` sur les points de terminaison d'export/téléchargement.
- **Clés DataProtection :** en mode `Auto`, persistées dans la base partagée (`data_protection_keys`) sur PostgreSQL/SQL Server pour la haute disponibilité multi-nœuds, et dans `Guichet:DataProtection:KeysPath` (`App_Data/keys`) avec chiffrement DPAPI machine (`ProtectKeysWithDpapi(true)`) en mode mono-instance Windows/SQLite.
- **En-têtes HTTP et limitation de débit :** `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy`, `Permissions-Policy`, `Content-Security-Policy` (polices 100 % auto-hébergées dans `wwwroot/polices/`), suppression de `Server` et `X-Powered-By` y compris sur `/health/*` (IIS et Kestrel), rate-limit 60 req/min sur `/health/*` et 20 req/min (politique `export`) sur les exports CSV et `/compliance/dossier.zip`.

---

## 3. Configuration (`appsettings.Production.json`)

Utilisez le modèle de référence `docs/appsettings.Production.example.json`. Paramètres clés :

| Clé | Rôle | Valeur recommandée en production |
|---|---|---|
| `AllowedHosts` | Hôtes HTTP autorisés | FQDN exact (ex. `guichet.organisation.example`) |
| `Guichet:TimeZone` | Fuseau horaire d'affichage | `America/Toronto` (ou fuseau IANA/Windows local) |
| `Guichet:RoleGroups` | Groupes AD → rôles applicatifs | 4 groupes de sécurité dédiés |
| `Guichet:Directory:Mode` | Connecteur annuaire AD | `Ldap` (port `636`, `UseSsl: true`, `Negotiate`) |
| `Guichet:Directory:WritesEnabled` | Portillon d'écriture AD | `false` au démarrage initial, puis `true` après recette |
| `Guichet:DataProtection:KeysPath` | Clés antiforgery/session | `App_Data/keys` |
| `Guichet:Logging:FilePath` | Journaux quotidiens rotatifs | `App_Data/logs` (`RetainedDays: 30`) |
| `Guichet:Backup:*` | Sauvegardes SQLite automatiques | `App_Data/backups`, 24 h, rétention 14 j, `MaxAgeHours: 36` |
| `Guichet:Entra:Mode` | Module Microsoft Entra ID | `Disabled` (AD sur site seul) ou `Graph` (requiert une licence Microsoft Entra ID P2 pour PIM/Paquets/Revues) |
| `Guichet:Entra:CertificatePath` | Certificat X.509 de l'app Entra | Chemin `.pfx` hors dépôt (mot de passe par variable d'environnement) |
| `Guichet:Entra:BreakGlassAccounts` | Comptes de secours autorisés | Liste documentée d'UPN de secours — par défense en profondeur, toute tentative permanente (`IsPermanentAttempt`) hors liste est bloquée (alerte SIEM `Critical`) ; les comptes listés exigent ticket + justification sans confirmation MFA interactive (alerte SIEM `High`) |
| `Guichet:Siem:*` | Émission SIEM | `App_Data/siem` (JSONL 90 j) + `WebhookUrl` optionnel |

### 3.1 Configuration de la base de données (SQLite, SQL Server ou PostgreSQL)

L'application **crée automatiquement toutes les tables, index et déclencheurs d'immuabilité au premier démarrage** : aucun script SQL manuel n'est nécessaire. Choisissez le moteur adapté à votre infrastructure :

1. **SQLite (par défaut — aucune installation, IIS mono-instance) :**
   - Aucun serveur de base de données requis.
   - Au premier démarrage, l'application crée automatiquement `App_Data/guichet.db` (le gMSA du pool IIS doit avoir le droit `Modification` sur `App_Data\`).
   - Conserver `maxProcesses = 1` sur le pool IIS.

2. **SQL Server (recommandé en entreprise / IIS multi-nœuds) :**
   - Créer une **base de données vide** (le nom est libre, par exemple `GuichetAcces`) et accorder `db_owner` au gMSA IIS (ou à un compte SQL dédié) :
     ```sql
     CREATE DATABASE GuichetAcces;
     GO
     USE GuichetAcces;
     GO
     CREATE LOGIN [CORP\gMSA-Guichet$] FROM WINDOWS;
     CREATE USER [CORP\gMSA-Guichet$] FOR LOGIN [CORP\gMSA-Guichet$];
     ALTER ROLE db_owner ADD MEMBER [CORP\gMSA-Guichet$];
     GO
     ```
   - Ajouter le fournisseur et la chaîne de connexion dans `appsettings.Production.json` :
     ```json
     "ConnectionStrings": {
       "Guichet": "Server=sql01.corp.local;Database=GuichetAcces;Integrated Security=True;Encrypt=True;TrustServerCertificate=False;"
     },
     "Guichet": {
       "Storage": {
         "Provider": "SqlServer"
       }
     }
     ```
   - Au démarrage, `SqlServerDatabase.Initialize()` crée automatiquement l'ensemble du schéma et des déclencheurs d'audit.

3. **PostgreSQL (optionnel — Linux / haute disponibilité multi-nœuds) :**
   - Créer une base vide et un rôle disposant des droits sur le schéma `public`, puis configurer `"Guichet:Storage:Provider": "PostgreSql"` et `"ConnectionStrings:Guichet": "Host=pg01.corp.local;Port=5432;Database=guichet;Username=guichet;Password=...;SSL Mode=Require;"`. Le schéma est créé automatiquement au premier démarrage.

### Permissions Microsoft Graph requises (mode `Graph`)
Inscription d'application démon Entra ID avec **consentement administrateur** et **licence Entra ID P2** :
- `Organization.Read.All`, `User.Read.All`
- `Group.ReadWrite.All` (ou `GroupMember.ReadWrite.All`)
- `RoleEligibilitySchedule.Read.Directory`, `RoleAssignmentSchedule.ReadWrite.Directory`
- `EntitlementManagement.ReadWrite.All`
- `AccessReview.ReadWrite.All`

---

## 4. Déploiement, retour arrière et supervision

### 4.1 Publication et déploiement IIS
```powershell
dotnet publish src/Guichet.Acces.Web/Guichet.Acces.Web.csproj -c Release -o publish
Compress-Archive -Path publish\* -DestinationPath C:\Guichet\releases\guichet-v3.0.zip -Force
```
Sur le serveur IIS (PowerShell administrateur) :
```powershell
.\scripts\exploitation\Deploy-GuichetIis.ps1 `
    -PackageZip "C:\Guichet\releases\guichet-v3.0.zip" `
    -SitePath "C:\inetpub\guichet" `
    -AppPoolName "Guichet" `
    -HealthUrl "https://guichet.organisation.example/health/ready"
```
Le script arrête le pool, sauvegarde l'installation existante, préserve `appsettings.Production.json` et `App_Data\`, vérifie `maxProcesses = 1`, redémarre le pool et exécute la sonde de santé.

### 4.2 Retour arrière (Rollback)
```powershell
.\scripts\exploitation\Deploy-GuichetIis.ps1 `
    -RollbackFrom "C:\Guichet\backups-deploiement\avant-YYYYMMDD-HHMMSS" `
    -SitePath "C:\inetpub\guichet" `
    -AppPoolName "Guichet" `
    -HealthUrl "https://guichet.organisation.example/health/ready"
```

### 4.3 Supervision et alertes
Planifier `scripts/exploitation/Test-GuichetHealth.ps1 -BaseUrl "https://guichet.organisation.example"` dans SCOM, Zabbix, PRTG ou le Planificateur de tâches :
- **Code `0` (`Healthy`)** : tous les contrôles sont sains.
- **Code `1` (`Degraded`)** : HTTP 200 mais échec de provisionnement, dérive AD ou sauvegarde périmée → alerte d'avertissement.
- **Code `2` (`Unhealthy`)** : base/disque/Graph en échec ou service inaccessible → alerte critique.

---

## 5. Exploitation courante et dépannage

- **Journaux :** `App_Data\logs\guichet-YYYYMMDD.log` + Observateur d'événements Windows + `App_Data\siem\siem-YYYYMMDD.jsonl`.
- **Restauration SQLite :** arrêter le pool IIS, copier un fichier vérifié de `App_Data\backups\guichet-*.db` sur `App_Data\guichet.db`, supprimer les fichiers `-wal`/`-shm`, redémarrer le pool et vérifier la chaîne sur `/audit`.
- **Rotation des certificats LDAPS / Entra :** importer la nouvelle CA dans `LocalMachine\Root` (LDAPS) ou renouveler le `.pfx` avant expiration (Entra), puis vérifier `/administration` et `/health/ready`.
- **Erreur 401.1 Kerberos sur IIS :** vérifier `useAppPoolCredentials="true"` dans `web.config` et l'unicité du SPN `HTTP/<fqdn>` sur le gMSA (`setspn -Q HTTP/<fqdn>`).
- **Avertissement PIM `AadPremiumLicenseRequired` / `NoLicense` :** confirmer la licence Entra ID P2 active sur le tenant et le consentement administrateur des permissions Graph.

---

## 6. Annexe — Guide d'intégration en production (environnement AD et Entra ID existant)

> **Contexte :** ce guide s'adresse à une infrastructure d'entreprise déjà en place (forêt Active Directory, PKI/LDAPS interne, postes clients gérés par GPO et tenant Microsoft Entra ID existants, entreprise privée, organisme public, santé, éducation). Il ne recrée ni l'AD ni le tenant : il provisionne **uniquement** les objets dédiés à l'application (1 gMSA, 1 SPN, 4 groupes de rôles, la délégation `member` sur l'OU cible, le site IIS HTTPS et, pour la phase 2, 1 inscription d'application Entra).  
> **Variables à adapter avant exécution :** remplacer `CORP`, `corp.local`, `guichet.organisation.example`, `SRV-GUICHET01`, `OU=Groupes,DC=corp,DC=local` et l'empreinte du certificat TLS par vos valeurs réelles.

### Étape 1 — Prérequis Windows Server et IIS (sur `SRV-GUICHET01`)

```powershell
# 1. Installer IIS, Windows Authentication et WebSockets (requis pour Blazor Server)
Install-WindowsFeature -Name Web-Server, Web-Windows-Auth, Web-WebSockets, Web-Mgmt-Console, RSAT-AD-PowerShell

# 2. Installer le « .NET 10.0 Hosting Bundle » (téléchargé depuis Microsoft)
#    puis redémarrer IIS :
iisreset

# 3. Vérifier la présence du runtime ASP.NET Core 10
dotnet --list-runtimes
# Attendu : Microsoft.AspNetCore.App 10.0.x
```

### Étape 2 — Active Directory : gMSA, SPN, groupes RBAC et délégation `member` (sur un contrôleur de domaine)

```powershell
Import-Module ActiveDirectory

$iisHost = "SRV-GUICHET01$"
$fqdn    = "guichet.organisation.example"
$gmsa    = "gMSA-Guichet"
$ouGroups = "OU=Groupes,DC=corp,DC=local"
$ouRoles  = "OU=Groupes-Securite,DC=corp,DC=local"

# 1. Vérifier qu'une clé racine KDS existe (sinon : Add-KdsRootKey -EffectiveImmediately)
Get-KdsRootKey

# 2. Créer le gMSA (Nom <= 15 caractères) et autoriser le serveur IIS
New-ADServiceAccount -Name $gmsa `
    -DNSHostName "gmsa-guichet.corp.local" `
    -PrincipalsAllowedToRetrieveManagedPassword $iisHost

# 3. Enregistrer le SPN Kerberos sur le gMSA (unique dans la forêt)
setspn -S "HTTP/$fqdn" "CORP\$gmsa$"
setspn -Q "HTTP/$fqdn"

# 4. Créer les 4 groupes de sécurité RBAC (Guichet:RoleGroups)
foreach ($g in @("GG-Guichet-Demandeurs","GG-Guichet-Approbateurs","GG-Guichet-Proprietaires","GG-Guichet-Auditeurs")) {
    if (-not (Get-ADGroup -Filter "Name -eq '$g'" -ErrorAction SilentlyContinue)) {
        New-ADGroup -Name $g -GroupScope Global -GroupCategory Security -Path $ouRoles
    }
}

# 5. Déléguer UNIQUEMENT WriteProperty(member) au gMSA sur l'OU des groupes gérés
$sid = (Get-ADServiceAccount $gmsa).SID
$memberGuid = [Guid]"bf9679c0-0de6-11d0-a285-00aa003049e2"
$acl = Get-Acl "AD:\$ouGroups"
$rule = New-Object System.DirectoryServices.ActiveDirectoryAccessRule(
    $sid,
    [System.DirectoryServices.ActiveDirectoryRights]::WriteProperty,
    [System.Security.AccessControl.AccessControlType]::Allow,
    $memberGuid,
    [System.DirectoryServices.ActiveDirectorySecurityInheritance]::All
)
$acl.AddAccessRule($rule)
Set-Acl -Path "AD:\$ouGroups" -AclObject $acl
```

### Étape 3 — Installer le gMSA et vérifier LDAPS :636 (sur `SRV-GUICHET01`)

```powershell
Install-ADServiceAccount -Identity "gMSA-Guichet"
Test-ADServiceAccount -Identity "gMSA-Guichet"   # Doit retourner True

# Vérifier que le port LDAPS 636 répond et que la chaîne CA est approuvée
Test-NetConnection -ComputerName "dc01.corp.local" -Port 636
```

### Étape 4 — Créer le répertoire, les droits NTFS, le pool IIS et le site HTTPS (sur `SRV-GUICHET01`)

```powershell
Import-Module WebAdministration

$sitePath = "C:\inetpub\guichet"
$appData  = Join-Path $sitePath "App_Data"
$poolName = "Guichet"
$siteName = "Guichet"
$fqdn     = "guichet.organisation.example"
$certThumbprint = "<EMPREINTE_CERTIFICAT_TLS_LOCALMACHINE_MY>"

# 1. Répertoires et permissions NTFS (Modifier pour le gMSA sur App_Data uniquement)
New-Item -ItemType Directory -Path $appData -Force | Out-Null
icacls $sitePath /grant 'CORP\gMSA-Guichet$:(OI)(CI)(RX)' /T
icacls $appData  /grant 'CORP\gMSA-Guichet$:(OI)(CI)(M)'  /T

# 2. Pool d'applications (No Managed Code, mono-instance maxProcesses=1, identité gMSA)
New-WebAppPool -Name $poolName
Set-ItemProperty "IIS:\AppPools\$poolName" -Name managedRuntimeVersion -Value ""
Set-ItemProperty "IIS:\AppPools\$poolName" -Name processModel.identityType -Value "SpecificUser"
Set-ItemProperty "IIS:\AppPools\$poolName" -Name processModel.userName -Value 'CORP\gMSA-Guichet$'
Set-ItemProperty "IIS:\AppPools\$poolName" -Name processModel.password -Value ""
Set-ItemProperty "IIS:\AppPools\$poolName" -Name processModel.maxProcesses -Value 1

# 3. Site IIS HTTPS
New-Website -Name $siteName -PhysicalPath $sitePath -ApplicationPool $poolName `
    -HostHeader $fqdn -Port 443 -Protocol https
$binding = Get-WebBinding -Name $siteName -Protocol https
$binding.AddSslCertificate($certThumbprint, "My")

# (Optionnel) Désactiver Default Web Site s'il est inutilisé
Stop-Website -Name "Default Web Site" -ErrorAction SilentlyContinue
```

### Étape 5 — Créer `appsettings.Production.json` (sur `SRV-GUICHET01`)

1. Copier `docs/appsettings.Production.example.json` vers `C:\inetpub\guichet\appsettings.Production.json`.
2. Adapter :
   - `AllowedHosts` : `"guichet.organisation.example"`
   - `Guichet:TimeZone` : `"America/Toronto"`
   - `Guichet:Directory:Server`, `SearchBase`, `UsersSearchBase`, `ManagedGroupPrefix`
   - `Guichet:Directory:WritesEnabled` : laisser à `false` pour le premier test lecture
   - `Guichet:RoleGroups` : les 4 groupes AD créés à l'étape 2
   - `Guichet:Email` : activer si un relais SMTP interne est disponible
   - **Base de données :** conserver SQLite par défaut (créé automatiquement dans `App_Data\guichet.db`) ou configurer SQL Server / PostgreSQL selon le §3.1

### Étape 6 — Déployer l'application et valider (sur `SRV-GUICHET01`)

```powershell
.\scripts\exploitation\Deploy-GuichetIis.ps1 `
    -PackageZip "C:\Guichet\releases\guichet-v3.0.zip" `
    -SitePath "C:\inetpub\guichet" `
    -AppPoolName "Guichet" `
    -HealthUrl "https://guichet.organisation.example/health/ready"

# Valider WIA/Kerberos et la configuration IIS
.\scripts\recette\smoke-iis.ps1 `
    -BaseUrl "https://guichet.organisation.example" `
    -WebConfigPath "C:\inetpub\guichet\web.config"
```

Vérifier ensuite que `C:\inetpub\guichet\App_Data\keys\key-*.xml` (chiffrée DPAPI) et `App_Data\logs\guichet-YYYYMMDD.log` sont créés sans avertissement. Une fois la lecture validée sur `/groupes` et `/administration`, passer `Guichet:Directory:WritesEnabled` à `true` et redémarrer le pool (`Restart-WebAppPool Guichet`).

### Étape 7 — GPO postes clients (WIA transparent Edge) et supervision

Créer une GPO liée aux OU des postes utilisateurs :
- **Ordinateur (`HKLM\SOFTWARE\Policies\Microsoft\Edge`):**
  - `AuthServerAllowlist` (`REG_SZ`) = `https://guichet.organisation.example,guichet.organisation.example`
  - `AuthNegotiateDelegateAllowlist` (`REG_SZ`) = `guichet.organisation.example`
- **Utilisateur (`HKCU\Software\Policies\Microsoft\Windows\CurrentVersion\Internet Settings\ZoneMapKey`):**
  - `https://guichet.organisation.example` (`REG_SZ`) = `1` (Zone Intranet)

Planifier la sonde de supervision toutes les 5 minutes :
```powershell
.\scripts\exploitation\Test-GuichetHealth.ps1 -BaseUrl "https://guichet.organisation.example"
```
Configurer l'outil de supervision pour alerter sur le code de sortie **`1` (`Degraded`)** et **`2` (`Unhealthy`)**.

### Étape 8 — Activation de Microsoft Entra ID (optionnel)

1. Créer une **Inscription d'application** dans Microsoft Entra ID (type démon).
2. Déposer un certificat X.509 sur le serveur IIS (`C:\Guichet\certs\entra-daemon.pfx`, lecture restreinte au gMSA) et importer la clé publique (`.cer`) dans Entra ID.
3. Attribuer les permissions d'application Graph listées en §3 et accorder le **consentement administrateur**.
4. Dans `appsettings.Production.json`, passer `Guichet:Entra:Mode` à `"Graph"`, renseigner `TenantId`, `ClientId`, `CertificatePath`, `BreakGlassAccounts` (et `Guichet:Siem:WebhookUrl` si souhaité), définir le mot de passe du certificat via variable d'environnement du pool (`Guichet__Entra__CertificatePassword`), redémarrer le pool et vérifier la sonde `graph` dans `/administration` et `/health/ready`.

### Checklist de validation Go-Live

- [ ] `https://guichet.organisation.example/health/live` → `HTTP 200`, sans en-tête `Server` ni `X-Powered-By`.
- [ ] `https://guichet.organisation.example/health/ready` → `HTTP 200` `Healthy` (`sqlite`/`sqlserver`/`postgresql`, `disk`, `backup`, `provisioning`, + `graph` si Entra ID est activé).
- [ ] `C:\inetpub\guichet\App_Data\keys\key-*.xml` présente et chiffrée DPAPI.
- [ ] `C:\inetpub\guichet\App_Data\logs\guichet-YYYYMMDD.log` actif sans erreur.
- [ ] `AppPool` IIS configuré avec `maxProcesses = 1` et identité `gMSA-Guichet$`.
- [ ] Connexion Edge transparente (sans invite de mot de passe) depuis un poste client du domaine.
- [ ] Un utilisateur sans groupe RBAC est redirigé vers `/acces-refuse`.
- [ ] Un `Demandeur` est bloqué sur `/approbations`, `/groupes`, `/expirations`, `/revues-acces`, `/audit` et `/administration`.
- [ ] Un `Auditeur` vérifie l'intégrité sur `/audit` (`Vérifiée`) et exporte en CSV.
- [ ] Sonde `Test-GuichetHealth.ps1` intégrée à la supervision et test de rollback validé.

---

## 9. Capacités v3.0 — Haute disponibilité, Docker, OIDC, SoD, ITSM, Conformité et Marque blanche

La version 3.0 étend le socle IIS/SQLite pour toute organisation (entreprise privée, organisme public, santé, éducation) sans dépendance SaaS obligatoire :

- **Multi-bases et haute disponibilité :** choisir `Sqlite`, `SqlServer` ou `PostgreSql` via `Guichet:Storage:Provider` et `ConnectionStrings:Guichet`. Les travailleurs d'arrière-plan acquièrent un bail distribué dans `distributed_leases`, la chaîne `audit_entries` est sérialisée en base (`sp_getapplock` / `pg_advisory_xact_lock`) et les clés DataProtection sont stockées en base partagée (`data_protection_keys` en mode `Auto`/`Database`, avec repli DPAPI sur IIS mono-instance).
- **Conteneurisation Linux optionnelle et OIDC/Entra ID PKCE :** pour les organisations préférant les conteneurs Linux à Windows/IIS, déployer via `Dockerfile` (image .NET 10 non privilégiée) et `docker-compose.yml` (`cp .env.example .env`, adapter `.env`, puis `docker compose up -d`). L'authentification duale conserve WIA/Kerberos sous IIS et ajoute `Guichet:Authentication:Mode=Oidc` (opt-in, Authorization Code + PKCE obligatoire, mappage des revendications `groups`/`roles`).
- **Approbation multiniveau et moteur SoD :** configurer des circuits multi-paliers et l'escalade automatique sous `Guichet:Workflows`, ainsi que la matrice de séparation des tâches (`sod_rules` / `Guichet:Sod`) en modes `Avertissement` ou `Blocage` (audit + SIEM).
- **Connecteurs ITSM :** activer `Guichet:Itsm` (opt-in, fermeture par défaut) vers **ServiceNow** (Table API + `work_notes`) ou **Jira Service Management** (REST API v3 + commentaires ADF) ; toute indisponibilité ITSM reste non bloquante pour le journal `audit_entries`.
- **Recertification et dossiers de preuves signés :** planifier des campagnes périodiques sous `Guichet:Recertification` (`recertification_campaigns` / `recertification_items`, révocation automatique optionnelle via `RecertificationWorker`) et exporter en un clic `/compliance/dossier.zip` (PDF + manifeste JSON + empreintes SHA-256 + signature détachée X.509 locale PKCS#7/CMS via `Guichet:EvidenceSigning`).
- **Internationalisation `FR`/`EN`/`ES` et marque blanche multi-nœuds :** langue d'interface, notifications et dossiers PDF localisés (`fr`, `en`, `es`, repli vers `fr`) et personnalisation visuelle persistée dans `portal_settings` (logos clair `/branding/logo` et sombre `/branding/logo-dark`, palette primaire/accent, domaine courriel, pied de page et message d'accueil).


