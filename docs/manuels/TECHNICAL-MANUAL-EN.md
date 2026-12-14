# Technical and Operations Manual — Access Portal (*Guichet des accès*)

**Version:** 3.0 (.NET 10 / Blazor Interactive Server / IIS & Linux Docker / Multi-DB HA / AD LDAPS / Entra ID & OIDC PKCE)  
**Target Audience:** System Administrators (IIS/Linux/Docker/AD), Security Engineering, Developers

---

## 1. Technical Architecture

The solution follows Clean Architecture (`Guichet.Acces.slnx`) on **.NET 10**:

- **`Guichet.Acces.Domain`**: core domain entities (`AccessRequest`, statuses, domain invariants).
- **`Guichet.Acces.Application`**: use cases (`ApprovalService`, `AccessProvisioningService`, `MembershipService`, `BulkImportService`, `MembershipExpirationService`, `EntraGovernanceService`, contracts `IAuditLog`, `IBackupService`, `IEntraGraphConnector`, `ISiemEmitter`).
- **`Guichet.Acces.Infrastructure`**:
  - **On-Prem Active Directory:** `LdapDirectoryGroupReader` (LDAP paging, `member;range`, lightweight `range=0-0` counts, dynamic `managedBy` discovery) and `LdapDirectoryMembershipWriter` (LDAPS :636, gMSA, `allowedAttributesEffective` pre-check).
  - **Microsoft Entra ID:** `EntraTokenProvider` (OAuth 2.0 `client_credentials` using X.509 `RS256` JWT assertion or `client_secret`), `GraphEntraConnector` (Microsoft Graph v1.0), `DemoEntraConnector`, `CompositeSiemEmitter` (daily JSONL sink + optional HTTP JSON webhook).
  - **Persistence (Multi-DB & HA):** **SQLite WAL** (`App_Data/guichet.db`, per-connection `PRAGMA busy_timeout = 5000`, `BEGIN IMMEDIATE` audit transactions, immutable `audit_entries` triggers, `VACUUM INTO` + `PRAGMA integrity_check` backups), **PostgreSQL** (`Npgsql`, `pg_advisory_xact_lock`, PL/pgSQL immutability triggers), and **SQL Server** (`sp_getapplock`, `HOLDLOCK`, T-SQL immutability triggers), selected via `Guichet:Storage:Provider` and `ConnectionStrings:Guichet`. Distributed worker leases (`IDistributedLeaseStore` / `distributed_leases`) and shared DataProtection keys (`data_protection_keys`) enable active-active multi-node deployments.
- **`Guichet.Acces.Web`**: **Blazor Interactive Server** UI (trilingual **FR / EN / ES** with shared multi-node white-label branding), IIS in-process hosting or non-root Linux Docker container, dual authentication (**WIA/Kerberos** with `useAppPoolCredentials="true"` by default + opt-in **OIDC / Entra ID PKCE** via `/connexion/oidc`), `SecurityHeadersMiddleware`, rate limiting, `RollingFileLoggerProvider`, `DisplayClock` (`Guichet:TimeZone`), shared DB or DPAPI-encrypted DataProtection keys, and 5 distributed-lease `BackgroundService` workers (`ProvisioningWorker`, `MembershipExpirationWorker`, `NotificationWorker`, `BackupWorker`, `RecertificationWorker`).

---

## 2. Hosting Prerequisites and Security Hardening

### 2.1 IIS Host (Windows Server 2022/2025)
- **.NET 10 Hosting Bundle** installed (`Microsoft.AspNetCore.App 10.0.x`).
- **IIS Site:** **HTTPS** binding with an internal TLS certificate, HTTP-to-HTTPS redirect, AppPool set to **No Managed Code**. Set **`maxProcesses = 1`** when running single-node **SQLite**; active-active multi-node hosting (multiple IIS replicas or Linux Docker containers) is supported when configured with **PostgreSQL** or **SQL Server**, distributed leases (`distributed_leases`), and shared database DataProtection keys (`Guichet:DataProtection:StorageMode = Auto` or `Database`).
- **gMSA Service Identity:** AppPool running as `DOMAIN\gMSA-Guichet$`, SPN `HTTP/<fqdn>` registered on the gMSA, **`useAppPoolCredentials="true"`** in `web.config` (mandatory for Kerberos), NTFS `Modify` permissions on `App_Data\` (`guichet.db`, `backups\`, `logs\`, `keys\`, `siem\`).
- **Least-Privilege AD Delegation:** `WriteProperty` ACE limited to the `member` attribute on managed OUs only (zero Domain Admin privileges).
- **Client Workstation GPO (Seamless WIA in Edge):** `AuthServerAllowlist` and `AuthNegotiateDelegateAllowlist` with the HTTPS FQDN, plus Intranet zone (`ZoneMapKey = 1`).

### 2.2 Built-In Application Hardening
- **Authentication:** Default mode is **Windows** (WIA/Kerberos). Opt-in **OIDC / Entra ID SSO** (`Guichet:Authentication:Mode=Oidc`, `Oidc:Enabled=true`, mandatory Authorization Code + PKCE, `/connexion/oidc` and `/deconnexion/oidc` with strict open-redirect protection) is fail-closed at startup if `Authority` (HTTPS), `ClientId`, or `RequireHttpsMetadata` (outside `Development`) is invalid. `Authentication:Mode=Test` and `SeedDemoData=true` fail fast at startup outside `Development`. Base `appsettings.json` contains no demo accounts.
- **RBAC:** Prefer AD security group or OIDC `groups`/`roles` claim mapping via `Guichet:RoleGroups` (`Demandeur`, `Approbateur`, `Proprietaire`, `Auditeur`); `Guichet:Users` also hot-reloads on config change. Authorization policies: `GuichetUser` (`/`, `/tableau-de-bord`, `/demandes`, `/notifications`, `/roles-entra`, `/branding/logo`, `/branding/logo-dark`), `GuichetGovernance` (`/approbations`, `/expirations`, `/groupes`, `/revues-acces`, `/revues-acces/{id}/export.csv`, `/administration`), `GuichetOwner` (`/imports`), `GuichetAuditor` (`/audit`, `/audit/export.csv`, `/compliance/dossier.zip`). Denied authenticated requests redirect to `/acces-refuse` (`302`) on interactive UI pages and return `403 Forbidden` directly on export/download endpoints.
- **DataProtection Keys:** In `Auto` mode, persisted to the shared database (`data_protection_keys`) on PostgreSQL/SQL Server for multi-node HA, and persisted to `Guichet:DataProtection:KeysPath` (`App_Data/keys`) with Local Machine DPAPI (`ProtectKeysWithDpapi(true)`) on single-node Windows/SQLite (prevents ephemeral in-memory keys under gMSA `loadUserProfile=false`).
- **HTTP Security Headers & Rate Limiting:** `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy`, `Permissions-Policy`, `Content-Security-Policy` (100% self-hosted fonts under `wwwroot/polices/`), `Server` and `X-Powered-By` stripped including on `/health/*` (both IIS and Kestrel), rate limits of 60 req/min on `/health/*` and 20 req/min (`export` policy) on CSV exports and `/compliance/dossier.zip`.

---

## 3. Configuration (`appsettings.Production.json`)

Start from `docs/appsettings.Production.example.json`. Key settings:

| Key | Purpose | Recommended Production Value |
|---|---|---|
| `AllowedHosts` | Allowed HTTP hostnames | Exact FQDN (e.g. `guichet.organisation.example`) |
| `Guichet:TimeZone` | Display timezone | `America/Toronto` (any valid IANA or Windows timezone ID) |
| `Guichet:RoleGroups` | AD groups → app roles | 4 dedicated AD security groups |
| `Guichet:Directory:Mode` | On-prem AD connector | `Ldap` (port `636`, `UseSsl: true`, `Negotiate`) |
| `Guichet:Directory:WritesEnabled` | AD write circuit-breaker | `false` on initial install, then `true` after verification |
| `Guichet:DataProtection:KeysPath` | Antiforgery/session keys | `App_Data/keys` |
| `Guichet:Logging:FilePath` | Daily rolling logs | `App_Data/logs` (`RetainedDays: 30`) |
| `Guichet:Backup:*` | Automated SQLite backups | `App_Data/backups`, 24 h interval, 14-day retention, `MaxAgeHours: 36` |
| `Guichet:Entra:Mode` | Microsoft Entra ID module | `Disabled` (AD on-prem only) or `Graph` (requires Microsoft Entra ID P2 license for PIM/Entitlement/Reviews) |
| `Guichet:Entra:CertificatePath` | Entra daemon X.509 cert | `.pfx` path outside repo (password via environment variable) |
| `Guichet:Entra:BreakGlassAccounts` | Documented break-glass UPNs | Approved emergency accounts list — defense-in-depth blocks every permanent attempt (`IsPermanentAttempt`, `Critical` SIEM alert) outside this list; listed accounts require ticket + justification without interactive MFA confirmation (`High` SIEM alert) |
| `Guichet:Siem:*` | SIEM emission | `App_Data/siem` (JSONL, 90 days) + optional `WebhookUrl` |

### 3.1 Database Setup (SQLite, SQL Server, or PostgreSQL)

The application **automatically creates all tables, indexes, and immutability triggers on first startup** — no manual DDL scripts are required. Choose the database engine that fits your infrastructure:

1. **SQLite (Default — Zero Setup, Single-Node IIS):**
   - No database server installation is required.
   - On first startup, the application creates `App_Data/guichet.db` automatically (ensure the IIS AppPool gMSA has `Modify` permission on `App_Data\`).
   - Keep IIS `maxProcesses = 1`.

2. **SQL Server (Recommended for Enterprise / Multi-Node IIS):**
   - Create an **empty database** (you may choose any name, e.g. `GuichetAcces`) and grant `db_owner` to the IIS gMSA (or dedicated SQL login):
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
   - Add the provider and connection string to `appsettings.Production.json`:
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
   - On startup, `SqlServerDatabase.Initialize()` creates the full schema and audit immutability triggers automatically.

3. **PostgreSQL (Optional — Linux / Multi-Node HA):**
   - Create an empty database and role with privileges on the `public` schema, then configure `"Guichet:Storage:Provider": "PostgreSql"` and `"ConnectionStrings:Guichet": "Host=pg01.corp.local;Port=5432;Database=guichet;Username=guichet;Password=...;SSL Mode=Require;"`. The schema is created automatically on first startup.

### Required Microsoft Graph Application Permissions (`Graph` Mode)
Daemon App Registration with **Admin Consent** and an active **Entra ID P2 license**:
- `Organization.Read.All`, `User.Read.All`
- `Group.ReadWrite.All` (or `GroupMember.ReadWrite.All`)
- `RoleEligibilitySchedule.Read.Directory`, `RoleAssignmentSchedule.ReadWrite.Directory`
- `EntitlementManagement.ReadWrite.All`
- `AccessReview.ReadWrite.All`

---

## 4. Deployment, Rollback, and Monitoring

### 4.1 Build and IIS Deployment
```powershell
dotnet publish src/Guichet.Acces.Web/Guichet.Acces.Web.csproj -c Release -o publish
Compress-Archive -Path publish\* -DestinationPath C:\Guichet\releases\guichet-v3.0.zip -Force
```
On the IIS host (elevated PowerShell):
```powershell
.\scripts\exploitation\Deploy-GuichetIis.ps1 `
    -PackageZip "C:\Guichet\releases\guichet-v3.0.zip" `
    -SitePath "C:\inetpub\guichet" `
    -AppPoolName "Guichet" `
    -HealthUrl "https://guichet.organisation.example/health/ready"
```
The script stops the pool, creates a timestamped backup, preserves `appsettings.Production.json` and `App_Data\`, enforces `maxProcesses = 1`, restarts the pool, and runs the health probe.

### 4.2 Rollback
```powershell
.\scripts\exploitation\Deploy-GuichetIis.ps1 `
    -RollbackFrom "C:\Guichet\backups-deploiement\avant-YYYYMMDD-HHMMSS" `
    -SitePath "C:\inetpub\guichet" `
    -AppPoolName "Guichet" `
    -HealthUrl "https://guichet.organisation.example/health/ready"
```

### 4.3 Monitoring and Alerting
Schedule `scripts/exploitation/Test-GuichetHealth.ps1 -BaseUrl "https://guichet.organisation.example"` in SCOM, Zabbix, PRTG, or Windows Task Scheduler:
- **Exit `0` (`Healthy`):** all checks passing.
- **Exit `1` (`Degraded`):** HTTP 200 with provisioning failures, AD drift, or stale backup → warning alert.
- **Exit `2` (`Unhealthy`):** DB/disk/Graph failure or unreachable endpoint → critical alert.

---

## 5. Operations and Troubleshooting

- **Logs:** `App_Data\logs\guichet-YYYYMMDD.log` + Windows EventLog + `App_Data\siem\siem-YYYYMMDD.jsonl`.
- **SQLite Restore:** stop IIS AppPool, copy a verified `App_Data\backups\guichet-*.db` over `App_Data\guichet.db`, delete `-wal`/`-shm` files, start AppPool, and verify chain integrity on `/audit`.
- **LDAPS / Entra Certificate Rotation:** install renewed CA chain in `LocalMachine\Root` (LDAPS) or replace the `.pfx` before expiry (Entra), then validate via `/administration` and `/health/ready`.
- **HTTP 401.1 Kerberos on IIS:** confirm `useAppPoolCredentials="true"` in `web.config` and verify unique SPN `HTTP/<fqdn>` on the gMSA (`setspn -Q HTTP/<fqdn>`).
- **Graph `AadPremiumLicenseRequired` / `NoLicense`:** verify active Entra ID P2 licensing on the tenant and admin consent for the required Graph application permissions.

---

## 6. Appendix — Production Integration Guide (Existing AD & Entra ID Environment)

> **Context:** This guide targets an existing enterprise infrastructure (existing Active Directory forest, internal PKI/LDAPS, GPO-managed workstations, and existing Microsoft Entra ID tenant, private enterprise, public organization, healthcare, education). It does **not** recreate AD or Entra ID: it provisions **only** the application's dedicated footprint (1 gMSA, 1 SPN, 4 RBAC role groups, `member` delegation on the target OU, the HTTPS IIS site, and optionally 1 Entra daemon App Registration).  
> **Placeholders to replace:** update `CORP`, `corp.local`, `guichet.organisation.example`, `SRV-GUICHET01`, `OU=Groupes,DC=corp,DC=local`, and the TLS certificate thumbprint with your environment values.

### Step 1 — Windows Server & IIS Prerequisites (on `SRV-GUICHET01`)

```powershell
# 1. Install IIS, Windows Authentication, and WebSockets (required for Blazor Server)
Install-WindowsFeature -Name Web-Server, Web-Windows-Auth, Web-WebSockets, Web-Mgmt-Console, RSAT-AD-PowerShell

# 2. Install the ".NET 10.0 Hosting Bundle" (from Microsoft), then restart IIS:
iisreset

# 3. Verify ASP.NET Core 10 runtime is installed
dotnet --list-runtimes
# Expected: Microsoft.AspNetCore.App 10.0.x
```

### Step 2 — Active Directory: gMSA, SPN, RBAC Groups & `member` Delegation (on a Domain Controller)

```powershell
Import-Module ActiveDirectory

$iisHost  = "SRV-GUICHET01$"
$fqdn     = "guichet.organisation.example"
$gmsa     = "gMSA-Guichet"
$ouGroups = "OU=Groupes,DC=corp,DC=local"
$ouRoles  = "OU=Groupes-Securite,DC=corp,DC=local"

# 1. Verify a KDS Root Key exists (if not: Add-KdsRootKey -EffectiveImmediately)
Get-KdsRootKey

# 2. Create gMSA (SamAccountName <= 15 chars) and authorize the IIS host
New-ADServiceAccount -Name $gmsa `
    -DNSHostName "gmsa-guichet.corp.local" `
    -PrincipalsAllowedToRetrieveManagedPassword $iisHost

# 3. Register the Kerberos SPN on the gMSA (must be unique in the forest)
setspn -S "HTTP/$fqdn" "CORP\$gmsa$"
setspn -Q "HTTP/$fqdn"

# 4. Create the 4 RBAC security groups (Guichet:RoleGroups)
foreach ($g in @("GG-Guichet-Demandeurs","GG-Guichet-Approbateurs","GG-Guichet-Proprietaires","GG-Guichet-Auditeurs")) {
    if (-not (Get-ADGroup -Filter "Name -eq '$g'" -ErrorAction SilentlyContinue)) {
        New-ADGroup -Name $g -GroupScope Global -GroupCategory Security -Path $ouRoles
    }
}

# 5. Delegate ONLY WriteProperty(member) to the gMSA on the managed groups OU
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

### Step 3 — Install gMSA & Verify LDAPS :636 (on `SRV-GUICHET01`)

```powershell
Install-ADServiceAccount -Identity "gMSA-Guichet"
Test-ADServiceAccount -Identity "gMSA-Guichet"   # Must return True

# Verify LDAPS port 636 is reachable and internal CA is trusted
Test-NetConnection -ComputerName "dc01.corp.local" -Port 636
```

### Step 4 — Create Folders, NTFS ACLs, IIS AppPool & HTTPS Site (on `SRV-GUICHET01`)

```powershell
Import-Module WebAdministration

$sitePath = "C:\inetpub\guichet"
$appData  = Join-Path $sitePath "App_Data"
$poolName = "Guichet"
$siteName = "Guichet"
$fqdn     = "guichet.organisation.example"
$certThumbprint = "<TLS_CERTIFICATE_THUMBPRINT_IN_LOCALMACHINE_MY>"

# 1. Folders and NTFS permissions (Modify for gMSA on App_Data only)
New-Item -ItemType Directory -Path $appData -Force | Out-Null
icacls $sitePath /grant 'CORP\gMSA-Guichet$:(OI)(CI)(RX)' /T
icacls $appData  /grant 'CORP\gMSA-Guichet$:(OI)(CI)(M)'  /T

# 2. Application Pool (No Managed Code, single-instance maxProcesses=1, gMSA identity)
New-WebAppPool -Name $poolName
Set-ItemProperty "IIS:\AppPools\$poolName" -Name managedRuntimeVersion -Value ""
Set-ItemProperty "IIS:\AppPools\$poolName" -Name processModel.identityType -Value "SpecificUser"
Set-ItemProperty "IIS:\AppPools\$poolName" -Name processModel.userName -Value 'CORP\gMSA-Guichet$'
Set-ItemProperty "IIS:\AppPools\$poolName" -Name processModel.password -Value ""
Set-ItemProperty "IIS:\AppPools\$poolName" -Name processModel.maxProcesses -Value 1

# 3. HTTPS IIS Site
New-Website -Name $siteName -PhysicalPath $sitePath -ApplicationPool $poolName `
    -HostHeader $fqdn -Port 443 -Protocol https
$binding = Get-WebBinding -Name $siteName -Protocol https
$binding.AddSslCertificate($certThumbprint, "My")

# (Optional) Stop unused Default Web Site
Stop-Website -Name "Default Web Site" -ErrorAction SilentlyContinue
```

### Step 5 — Create `appsettings.Production.json` (on `SRV-GUICHET01`)

1. Copy `docs/appsettings.Production.example.json` to `C:\inetpub\guichet\appsettings.Production.json`.
2. Update:
   - `AllowedHosts`: `"guichet.organisation.example"`
   - `Guichet:TimeZone`: `"America/Toronto"` (or your local IANA/Windows timezone)
   - `Guichet:Directory:Server`, `SearchBase`, `UsersSearchBase`, `ManagedGroupPrefix`
   - `Guichet:Directory:WritesEnabled`: keep `false` for initial read-only verification
   - `Guichet:RoleGroups`: the 4 AD groups created in Step 2
   - `Guichet:Email`: enable if an internal SMTP relay is configured
   - **Database:** leave default SQLite (auto-created in `App_Data\guichet.db`) or configure SQL Server / PostgreSQL as shown in §3.1

### Step 6 — Deploy Application & Validate (on `SRV-GUICHET01`)

```powershell
.\scripts\exploitation\Deploy-GuichetIis.ps1 `
    -PackageZip "C:\Guichet\releases\guichet-v3.0.zip" `
    -SitePath "C:\inetpub\guichet" `
    -AppPoolName "Guichet" `
    -HealthUrl "https://guichet.organisation.example/health/ready"

# Validate WIA/Kerberos and IIS configuration
.\scripts\recette\smoke-iis.ps1 `
    -BaseUrl "https://guichet.organisation.example" `
    -WebConfigPath "C:\inetpub\guichet\web.config"
```

Confirm `C:\inetpub\guichet\App_Data\keys\key-*.xml` (DPAPI encrypted) and `App_Data\logs\guichet-YYYYMMDD.log` are created with zero warnings. After confirming read access on `/groupes` and `/administration`, switch `Guichet:Directory:WritesEnabled` to `true` and recycle (`Restart-WebAppPool Guichet`).

### Step 7 — Client Workstation GPO (Seamless Edge WIA) & Monitoring

Create a GPO linked to user workstation OUs:
- **Computer (`HKLM\SOFTWARE\Policies\Microsoft\Edge`):**
  - `AuthServerAllowlist` (`REG_SZ`) = `https://guichet.organisation.example,guichet.organisation.example`
  - `AuthNegotiateDelegateAllowlist` (`REG_SZ`) = `guichet.organisation.example`
- **User (`HKCU\Software\Policies\Microsoft\Windows\CurrentVersion\Internet Settings\ZoneMapKey`):**
  - `https://guichet.organisation.example` (`REG_SZ`) = `1` (Intranet Zone)

Schedule the monitoring probe every 5 minutes:
```powershell
.\scripts\exploitation\Test-GuichetHealth.ps1 -BaseUrl "https://guichet.organisation.example"
```
Configure alerting on exit codes **`1` (`Degraded`)** and **`2` (`Unhealthy`)**.

### Step 8 — Enable Microsoft Entra ID Integration (Optional)

1. Create a daemon **App Registration** in Microsoft Entra ID.
2. Store an X.509 `.pfx` certificate on the IIS host (`C:\Guichet\certs\entra-daemon.pfx`, read restricted to gMSA) and upload the public `.cer` to the App Registration.
3. Assign the Graph application permissions listed in §3 and grant **Admin Consent**.
4. In `appsettings.Production.json`, set `Guichet:Entra:Mode` to `"Graph"`, configure `TenantId`, `ClientId`, `CertificatePath`, `BreakGlassAccounts` (and optional `Guichet:Siem:WebhookUrl`), provide the certificate password via AppPool environment variable (`Guichet__Entra__CertificatePassword`), restart the AppPool, and verify the `graph` check on `/administration` and `/health/ready`.

### Go-Live Verification Checklist

- [ ] `https://guichet.organisation.example/health/live` returns `HTTP 200` without `Server` or `X-Powered-By` headers.
- [ ] `https://guichet.organisation.example/health/ready` returns `HTTP 200` `Healthy` (`sqlite`/`sqlserver`/`postgresql`, `disk`, `backup`, `provisioning`, + `graph` if Entra ID is enabled).
- [ ] `C:\inetpub\guichet\App_Data\keys\key-*.xml` exists and is DPAPI encrypted.
- [ ] `C:\inetpub\guichet\App_Data\logs\guichet-YYYYMMDD.log` is actively logging with no errors.
- [ ] IIS AppPool runs with `maxProcesses = 1` under `gMSA-Guichet$`.
- [ ] Seamless Edge SSO (no login prompt) verified from a domain workstation.
- [ ] User without an RBAC group is redirected to `/acces-refuse`.
- [ ] `Demandeur` is blocked on `/approbations`, `/groupes`, `/expirations`, `/revues-acces`, `/audit`, and `/administration`.
- [ ] `Auditeur` verifies hash chain integrity on `/audit` (`Vérifiée`) and exports CSV.
- [ ] `Test-GuichetHealth.ps1` is integrated into monitoring and rollback procedure verified.

---

## 9. v3.0 Capabilities — High Availability, Docker, OIDC, SoD, ITSM, Compliance & White-Label

Version 3.0 extends the IIS/SQLite foundation for any organization (private enterprise, public organization, healthcare, education) with zero mandatory SaaS dependencies:

- **Multi-database HA & distributed leases:** select `Sqlite`, `SqlServer`, or `PostgreSql` via `Guichet:Storage:Provider` and `ConnectionStrings:Guichet`. Background workers coordinate through database leases (`distributed_leases`), `audit_entries` chain writes are serialized at database level (`sp_getapplock` / `pg_advisory_xact_lock`), and DataProtection keys persist in the shared database (`data_protection_keys` in `Auto`/`Database` mode, keeping DPAPI fallback on single-node IIS).
- **Optional Linux Docker & OIDC / Entra ID PKCE:** for organizations preferring Linux containers over Windows/IIS, deploy with the non-root multi-stage .NET 10 `Dockerfile` and `docker-compose.yml` (`cp .env.example .env`, edit `.env`, then `docker compose up -d`). Dual authentication keeps IIS WIA/Kerberos intact and adds opt-in `Guichet:Authentication:Mode=Oidc` (fail-closed, mandatory Authorization Code + PKCE, `groups`/`roles` claim mapping).
- **Multi-level approvals & SoD engine:** configure chained approval tiers with automatic escalation under `Guichet:Workflows` and Segregation of Duties rules (`sod_rules` / `Guichet:Sod`) in `Warning` or `Block` enforcement modes (with immutable audit + SIEM events).
- **ITSM connectors:** opt-in `Guichet:Itsm` integration for **ServiceNow** (Table API + `work_notes`) and **Jira Service Management** (REST API v3 + ADF comments); temporary ITSM outages never block internal `audit_entries` persistence.
- **Automated recertification & signed evidence dossiers:** schedule periodic campaigns under `Guichet:Recertification` (`recertification_campaigns` / `recertification_items`, optional automatic revocation via distributed `RecertificationWorker`) and export one-click `/compliance/dossier.zip` bundles (PDF + JSON manifest + SHA-256 checksums + optional local X.509 PKCS#7/CMS detached signature via `Guichet:EvidenceSigning`).
- **Full `FR`/`EN`/`ES` i18n & multi-node white-label branding:** localized UI, notifications, and PDF dossiers (`fr`, `en`, `es`, safe fallback to `fr`) with branding persisted in shared `portal_settings` (light `/branding/logo` and dark `/branding/logo-dark` SVG-hardened logos, primary/accent palette, default email domain, footer, and welcome text).


