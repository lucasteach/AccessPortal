# User Manual — Access Portal (*Guichet des accès*)

**Version:** 3.0 (Multi-DB HA + On-Prem AD + Entra ID + OIDC PKCE + FR/EN/ES)  
**Target Audience:** Requesters, Approvers, Group Owners, and Auditors

---

## 1. Overview and Sign-In

The **Access Portal** centralizes access requests, multi-level approvals with Segregation of Duties (SoD), delegated Active Directory group management, Entra ID governance, periodic recertification, and tamper-evident audit trails.

- **Seamless Sign-In (WIA / Kerberos — Default on IIS):** Open the portal URL in **Microsoft Edge** from a domain-joined workstation. Your Windows session authenticates you automatically — no separate password prompt is needed.
- **OIDC / Entra ID SSO (Optional — `/connexion/oidc`):** When enabled by your organization (e.g., Linux Docker or cloud-hosted deployments), sign in via Authorization Code + PKCE using your corporate identity provider; roles are mapped automatically from `groups` / `roles` claims.
- **Access Denied (`/acces-refuse`):** If your account is not mapped to an application role (`Guichet:RoleGroups` or `Guichet:Users`), access is denied. Contact IT Support to request membership in the appropriate security group.
- **Languages (`FR` / `EN` / `ES`), Dark Mode & Accessibility:** Switch interface language between **Français**, **English**, and **Español** or toggle **« Mode sombre »** in the top bar (keyboard `Tab` + `Enter` or `Space`). The interface supports full keyboard navigation and up to **200% browser zoom** (`Ctrl` + `+` on Windows, `⌘` + `+` on macOS).

---

## 2. Roles and Access Matrix

| Page | Requester (*Demandeur*) | Approver (*Approbateur*) | Owner (*Propriétaire*) | Auditor (*Auditeur*) |
|---|:---:|:---:|:---:|:---:|
| Dashboard (`/`, `/tableau-de-bord`) | Yes | Yes | Yes | Yes |
| Requests (`/demandes`) | Submit / Track | View | View | View |
| Approvals (`/approbations`) | Denied | Decide (in scope) | Decide (managed groups) | View |
| AD Groups (`/groupes`) | Denied | Read-only | Add / Remove | Read-only |
| Bulk CSV Import (`/imports`) | Denied | Denied | Simulate + Execute | Denied |
| Expirations (`/expirations`) | Denied | Read-only | Schedule / Extend / Cancel | Read-only |
| Entra Roles (`/roles-entra`) | Yes | Yes | Yes | Yes |
| Access Reviews (`/revues-acces`) | Denied | Read-only + CSV | Certify / Revoke + CSV | Read-only + CSV |
| Audit Log (`/audit`, `/compliance/dossier.zip`) | Denied | Denied | Denied | View + Verify + CSV / Signed Dossier |
| Administration (`/administration`) | Denied | Read-only | Diagnostics + Backup / Cache | Read-only |
| Organization Logos (`/branding/logo`, `/branding/logo-dark`) | Yes (`GuichetUser`) | Yes (`GuichetUser`) | Yes (`GuichetUser`) | Yes (`GuichetUser`) |

---

## 3. Module Guides — Phase 1 (On-Premises Active Directory)

### 3.1 Dashboard (`/`)
Displays key counters, recent requests, upcoming expirations, and (for Auditors) the five latest immutable audit entries. Timestamps use the configured timezone (`Guichet:TimeZone`, default `America/Toronto`).

### 3.2 Submit an Access Request (`/demandes`)
1. Select the target **Active Directory group**, duration, and risk level, and enter a clear business justification (minimum 15 characters). (*Note: Entra ID PIM roles and Access Packages are requested from `/roles-entra`.*)
2. Submit the request — in-scope Approvers are notified automatically.
3. Track status updates in the requests list and under `/notifications`.

### 3.3 Review Approvals (`/approbations`)
1. Select a pending request under **En attente**.
2. Review requester identity, requested group/scope, and justification.
3. Click **Approuver** (optional comment) or **Refuser** (mandatory reason).
4. **Automatic Provisioning:** Approving an AD group request automatically applies membership via the gMSA service account; periodic reconciliation detects and flags drift.

### 3.4 Manage AD Groups (`/groupes`)
- **Approver / Auditor:** **Read-only** view of groups and members.
- **Owner:** Select a group in your scope (`managedBy` / `ManagedGroups`), enter the target user account and a **mandatory reason**, then click **Ajouter** or **Retirer**. AD ACLs are verified before every write and logged to the audit chain.

### 3.5 Bulk CSV Import (`/imports` — Owner)
1. Prepare a UTF-8 CSV file (`action;groupe;membre;motif` — max 500 rows, 1 MB).
2. Run **Simulation** first (no AD writes) to validate all rows.
3. Execute the batch: if a write fails mid-batch, the platform performs compensating rollback and records every step in the audit log.

### 3.6 Membership Expirations (`/expirations`)
- **Schedule:** Pick a managed group, active member, end date/time, and reason. An advance notice is sent 7 days before expiration.
- **Extend or Cancel:** Select an active expiration, choose a later date to extend (which rearms the 7-day notice), or click **Annuler l'expiration** with a mandatory reason (AD membership is preserved).

---

## 4. Module Guides — Phase 2 (Entra ID Governance)

### 4.1 PIM Roles, Access Packages, and Cloud Groups (`/roles-entra`)
- **PIM Role Activation (REQ-08):** Choose your eligible role, set duration (1–8 hours by default, bounded by the lower of `Guichet:Entra:MaxActivationHours` and the role eligibility's maximum duration), enter a **ticket number**, **justification**, and confirm **MFA**. Non-eligible role requests are rejected and audited as `"refus"`. Expiration displays in **both local time and UTC**, and the event is emitted to the SIEM.
- **Permanent Privileged Access Block (REQ-12):** As a defense-in-depth guardrail, any permanent assignment attempt (`IsPermanentAttempt`) is blocked with a `Critical` SIEM alert, except for accounts explicitly listed in `Guichet:Entra:BreakGlassAccounts`, which require a **ticket number** and **justification** (without requiring interactive MFA confirmation) and emit a `High` SIEM alert.
- **Access Packages (REQ-09):** Select a published package and provide justification to submit an *Entitlement Management* request.
- **Hybrid Group Guard (REQ-10):** Groups marked **Synchronisé AD** are mastered on-premises; cloud modification is blocked with a direct button to `/groupes` (AD module). Only **Entra Cloud** groups can be modified here.

### 4.2 Periodic Access Reviews (`/revues-acces`)
- **Owner:** Enter a justification and click **Certifier** or **Révoquer** for each access item.
- **Audit Evidence:** Click **Exporter les preuves CSV** to download a UTF-8 BOM Excel-safe CSV report of all review decisions.

---

## 5. Audit and Administration

### 5.1 Audit Log (`/audit` — Auditor Only)
- Filter by actor, group, date range, action, or outcome (50 rows per page, local time + UTC).
- Click **Vérifier l'intégrité** to recalculate and validate the SHA-256 hash chain.
- Click **Exporter CSV** (*Export CSV*) (`/audit/export.csv`) to export filtered entries (CSV formula injection is neutralized) or download the signed compliance evidence bundle at `/compliance/dossier.zip` (`GuichetAuditor`, rate-limited to 20 req/min under the `export` policy).

### 5.2 Administration (`/administration` — Governance Roles)
- View live `/health/ready` probe results, sanitized active configuration (including `Guichet:TimeZone`, no secrets exposed), and today's latest SIEM JSONL events.
- **Owners** can trigger an on-demand verified backup, clear the AD directory cache, or customize organization branding (including light `/branding/logo` and dark `/branding/logo-dark` logos served to authenticated `GuichetUser` roles).
