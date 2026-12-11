# Access Portal / Guichet des accès

![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet)
![Blazor](https://img.shields.io/badge/Blazor-Interactive%20Server-512BD4)
![License](https://img.shields.io/badge/License-AGPL--3.0%20%2F%20Commercial-blue)

**[English](#english) | [Français](#français)**

---

## English

### Overview

**Access Portal (*Guichet des accès*)** is an enterprise Identity & Access Governance (IGA) portal built with **.NET 10** and **Blazor Interactive Server**. It centralizes access requests, multi-role approvals, delegated **on-premises Active Directory** group management (Phase 1), and **Microsoft Entra ID** governance workflows (Phase 2), backed by a tamper-evident SHA-256 audit chain.

### Key Features

- **Phase 1 — On-Premises Active Directory:**
  - Seamless Windows Integrated Authentication (WIA / Kerberos) on IIS with gMSA service identity.
  - Least-privilege AD delegation (`WriteProperty` scoped strictly to the `member` attribute — zero Domain Admin required).
  - Access request & approval workflows with automatic provisioning, periodic drift reconciliation, scheduled membership expirations, and compensating-rollback bulk CSV imports.
- **Phase 2 — Microsoft Entra ID Governance:**
  - PIM eligible role activation with mandatory ticket, justification, MFA confirmation, and SIEM emission.
  - Permanent privileged access block (with documented break-glass account exceptions).
  - Entitlement Management Access Packages, periodic Access Reviews with Excel-safe CSV audit evidence, and Hybrid Group Guard preventing cloud edits on AD-synced groups.
- **Security, Audit & Operations:**
  - Tamper-evident SHA-256 hash-chained audit log, formula-injection-safe CSV exports, and daily JSONL / webhook SIEM integration.
  - DPAPI-encrypted DataProtection keys, strict HTTP security headers (CSP with self-hosted fonts), rate limiting, automated SQLite WAL backups (`VACUUM INTO` + integrity checks), and optional SQL Server backend.
  - Production-ready PowerShell scripts for IIS deployment, rollback, AD/gMSA provisioning, and health monitoring (`/health/live`, `/health/ready`).

### Tech Stack

- **Backend & UI:** .NET 10, ASP.NET Core, Blazor Interactive Server (Clean Architecture)
- **Directories:** On-Premises Active Directory (LDAPS :636 / gMSA) & Microsoft Graph v1.0 (Entra ID P2)
- **Persistence:** SQLite (WAL mode) or SQL Server
- **Hosting:** Windows Server / IIS (in-process)

### Documentation

- [User Manual (EN)](USER-MANUAL-EN.md)
- [Technical & Operations Manual (EN)](TECHNICAL-MANUAL-EN.md)

### License & Commercial Licensing

This project is dual-licensed:

1. **Open Source License (AGPL-3.0):**  
   Free to use, modify, and self-host under the terms of the [GNU Affero General Public License v3.0](LICENSE). If you modify the software and make it available to users over a network, or distribute it, you must release your complete corresponding source code under the same AGPL-3.0 license.

2. **Commercial License:**  
   If you wish to integrate **Access Portal** into a proprietary product, offer it as a white-label or managed commercial service (SaaS/MSP) without open-sourcing your modifications, or require commercial support, deployment assistance, and SLAs, a commercial license is available.  
   **Contact:** `<tu-correo@ejemplo.com>`

---

## Français

### Aperçu

**Guichet des accès** est un portail d'entreprise de gouvernance des identités et des accès (IGA) conçu en **.NET 10** et **Blazor Interactive Server**. Il centralise les demandes d'accès, les approbations, la gestion déléguée des groupes **Active Directory sur site** (Phase 1) et les flux de gouvernance **Microsoft Entra ID** (Phase 2), le tout adossé à un journal d'audit infalsifiable chaîné en SHA-256.

### Fonctionnalités clés

- **Phase 1 — Active Directory sur site :**
  - Authentification intégrée transparente (WIA / Kerberos) sous IIS avec identité de service gMSA.
  - Délégation AD au moindre privilège (`WriteProperty` limité strictement à l'attribut `member`, sans aucun droit *Domain Admin*).
  - Flux de demandes et d'approbations avec provisionnement automatique, réconciliation périodique des écarts, expirations planifiées et imports CSV en masse avec *rollback* compensatoire.
- **Phase 2 — Gouvernance Microsoft Entra ID :**
  - Activation de rôles PIM admissibles avec numéro de billet, justification, confirmation MFA et émission SIEM.
  - Blocage des attributions privilégiées permanentes (avec exceptions documentées pour les comptes *break-glass*).
  - Paquets d'accès (*Entitlement Management*), revues d'accès périodiques avec export CSV de preuves d'audit, et garde hybride empêchant la modification infonuagique des groupes synchronisés depuis AD.
- **Sécurité, Audit et Exploitation :**
  - Journal d'audit infalsifiable par chaîne de hachage SHA-256, exports CSV protégés contre l'injection de formules et émission SIEM (JSONL quotidien + webhook HTTP optionnel).
  - Clés DataProtection chiffrées par DPAPI, en-têtes de sécurité HTTP stricts (CSP avec polices auto-hébergées), limitation de débit, sauvegardes SQLite WAL automatisées (`VACUUM INTO` + vérification d'intégrité) et prise en charge optionnelle de SQL Server.
  - Scripts PowerShell prêts pour la production : déploiement IIS, retour arrière (*rollback*), provisionnement AD/gMSA et surveillance (`/health/live`, `/health/ready`).

- **Version 3.0 — Plateforme multi-organisation haute disponibilité (P1–P6) :**
  - **Haute disponibilité multi-bases (P1) :** prise en charge de SQLite, SQL Server et PostgreSQL (`Guichet:Storage:Provider`), baux distribués en base pour tous les travailleurs d'arrière-plan (`distributed_leases`) et partage multi-nœuds des clés DataProtection (`data_protection_keys`, repli DPAPI conservé sous IIS mono-instance).
  - **Déploiement moderne Docker et OIDC/Entra ID (P2) :** `Dockerfile` Linux .NET 10 multi-étapes non privilégié, `docker-compose.yml` PostgreSQL + LDAPS + sonde `/health`, et authentification duale WIA/Kerberos ou OIDC/Entra ID SSO (Authorization Code + PKCE, opt-in et fermeture par défaut).
  - **Approbation multiniveau et moteur SoD (P3) :** chaînes d'approbation configurables avec escalade automatique distribuée, anti-autoapprobation/anti-double-approbation, et règles de séparation des tâches (`sod_rules`) en modes `Avertissement` et `Blocage` avec audit et SIEM.
  - **Connecteurs ITSM (P4) :** port `IItsmConnector` opt-in pour ServiceNow (Table API + `work_notes`) et Jira Service Management (REST API v3 + ADF), avec publication d'audit non bloquante.
  - **Recertification et dossiers de preuves signés (P5) :** campagnes périodiques distribuées avec révocation automatique optionnelle, et export `/compliance/dossier.zip` (PDF + manifeste JSON + empreintes SHA-256 + signature numérique détachée X.509 locale PKCS#7/CMS sans dépendance SaaS).
  - **Internationalisation `FR`/`EN`/`ES` et marque blanche multi-nœuds (P6) :** localisation complète (interface, notifications, rapports PDF) et marque blanche persistée en base partagée (`portal_settings`, logos clair/sombre validés anti-XSS, palette, domaine courriel et pied de page).

### Pile technique

- **Backend & Interface :** .NET 10, ASP.NET Core, Blazor Interactive Server (Clean Architecture)
- **Annuaires & ITSM :** Active Directory sur site (LDAPS / gMSA), Microsoft Graph v1.0 (Entra ID P2), ServiceNow et Jira Service Management (opt-in)
- **Persistance :** SQLite (mode WAL), SQL Server ou PostgreSQL (multi-nœuds avec baux distribués)
- **Hébergement :** Windows Server / IIS (in-process) ou conteneur Docker Linux (.NET 10)

### Documentation

- [Manuel utilisateur (FR)](docs/manuels/MANUEL-UTILISATEUR-FR.md) · [User Manual (EN)](docs/manuels/USER-MANUAL-EN.md) · [Manual de usuario (ES)](docs/manuels/MANUAL-USUARIO-ES.md)
- [Manuel technique et d'exploitation (FR)](docs/manuels/MANUEL-TECHNIQUE-FR.md) · [Technical Manual (EN)](docs/manuels/TECHNICAL-MANUAL-EN.md)

### Licence et licence commerciale

Ce projet est distribué sous double licence (*Dual Licensing*) :

1. **Licence Open Source (AGPL-3.0) :**  
   Gratuit pour une utilisation, une modification et un auto-hébergement selon les termes de la [GNU Affero General Public License v3.0](LICENSE). Si vous modifiez le logiciel et le mettez à disposition d'utilisateurs via un réseau, ou si vous le redistribuez, vous devez publier l'intégralité du code source correspondant sous la même licence AGPL-3.0.

2. **Licence commerciale :**  
   Si vous souhaitez intégrer **Guichet des accès** dans un produit propriétaire, le proposer en marque blanche ou en service géré commercial (SaaS/MSP) sans publier votre code source, ou bénéficier d'un accompagnement au déploiement et d'un soutien commercial (SLA), une licence commerciale est disponible.  
   **Contact :** `luiscsaldarriaga@hotmail.com`