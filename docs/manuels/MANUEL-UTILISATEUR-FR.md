# Manuel utilisateur — Guichet des accès

**Version :** 3.0 (HA Multi-BD + AD on-prem + Entra ID + OIDC PKCE + FR/EN/ES)  
**Public cible :** Demandeurs, Approbateurs, Propriétaires de groupes et Auditeurs

---

## 1. Présentation et connexion

Le **Guichet des accès** centralise les demandes d'accès, approbations multiniveau avec séparation des tâches (SoD), écritures déléguées Active Directory, opérations de gouvernance Entra ID, recertifications périodiques et piste d'audit immuable.

- **Connexion transparente (WIA / Kerberos — par défaut sur IIS) :** ouvrez l'URL du guichet dans **Microsoft Edge** depuis votre poste du domaine. Votre session Windows vous connecte automatiquement, sans mot de passe supplémentaire.
- **Connexion OIDC / Entra ID SSO (optionnelle — `/connexion/oidc`) :** lorsque l'authentification OIDC est activée (ex. déploiement Docker Linux ou infonuagique), connectez-vous via Authorization Code + PKCE auprès de votre fournisseur d'identité ; vos rôles sont déduits automatiquement des revendications `groups` / `roles`.
- **Accès refusé (`/acces-refuse`) :** si votre compte n'appartient à aucun rôle configuré (`Guichet:RoleGroups` ou `Guichet:Users`), l'accès est refusé. Contactez le soutien TI pour demander votre intégration au groupe de sécurité approprié.
- **Langues (`FR` / `EN` / `ES`), mode sombre et accessibilité :** basculez la langue entre **Français**, **English** et **Español** ou activez **« Mode sombre »** dans la barre supérieure (clavier `Tab` + `Entrée` ou `Espace`). L'application est utilisable au clavier et jusqu'à un zoom de **200 %** (`Ctrl` + `+` sous Windows, `⌘` + `+` sous macOS).

---

## 2. Rôles et matrice d'accès

| Page | Demandeur | Approbateur | Propriétaire | Auditeur |
|---|:---:|:---:|:---:|:---:|
| Tableau de bord (`/`, `/tableau-de-bord`) | Oui | Oui | Oui | Oui |
| Demandes (`/demandes`) | Soumettre / suivre | Consultation | Consultation | Consultation |
| Approbations (`/approbations`) | Refusé | Décider (périmètre) | Décider (groupes gérés) | Consultation |
| Groupes AD (`/groupes`) | Refusé | Lecture seule | Ajouter / Retirer | Lecture seule |
| Import CSV (`/imports`) | Refusé | Refusé | Simulation + exécution | Refusé |
| Expirations (`/expirations`) | Refusé | Lecture seule | Planifier / Prolonger / Annuler | Lecture seule |
| Rôles Entra (`/roles-entra`) | Oui | Oui | Oui | Oui |
| Revues d'accès (`/revues-acces`) | Refusé | Lecture seule + CSV | Certifier / Révoquer + CSV | Lecture seule + CSV |
| Registre d'audit (`/audit`) | Refusé | Refusé | Refusé | Lecture + Intégrité + CSV |
| Administration (`/administration`) | Refusé | Lecture seule | Diagnostic + Sauvegarde / Cache | Lecture seule |

---

## 3. Guides par module — Phase 1 (Active Directory on-prem)

### 3.1 Tableau de bord (`/`)
Affiche vos compteurs clés, vos demandes récentes, les prochaines échéances et (pour l'Auditeur) les cinq derniers événements du registre d'audit. Toutes les heures sont affichées dans le fuseau configuré (`Guichet:TimeZone`, par défaut `America/Toronto`).

### 3.2 Soumettre une demande (`/demandes`)
1. Choisissez le **groupe Active Directory** ciblé, la durée, le niveau de risque et saisissez une justification claire (15 caractères minimum). (*Les rôles PIM et paquets d'accès Entra ID se demandent depuis `/roles-entra`.*)
2. Soumettez : les approbateurs du périmètre sont notifiés automatiquement.
3. Suivez l'état de vos dossiers dans la liste et dans `/notifications`.

### 3.3 Traiter les approbations (`/approbations`)
1. Sélectionnez un dossier dans l'onglet **En attente**.
2. Consultez l'identité du demandeur, la portée et la justification.
3. Cliquez sur **Approuver** (commentaire facultatif) ou **Refuser** (motif obligatoire).
4. **Provisionnement automatique :** pour un groupe AD, l'approbation déclenche l'ajout idempotent dans Active Directory par le compte de service gMSA et la réconciliation périodique vérifie l'absence de dérive.

### 3.4 Gérer les groupes AD (`/groupes`)
- **Approbateur / Auditeur :** consultation en **Lecture seule** des groupes et de leurs membres.
- **Propriétaire :** sélectionnez un groupe de votre périmètre (`managedBy` / `ManagedGroups`), saisissez l'identifiant du membre et un **motif obligatoire**, puis cliquez sur **Ajouter** ou **Retirer**. Chaque opération est vérifiée contre les ACL AD et consignée au registre d'audit.

### 3.5 Import CSV en lot (`/imports` — Propriétaire)
1. Préparez un fichier CSV UTF-8 (`action;groupe;membre;motif` — maximum 500 lignes, 1 Mo).
2. Lancez d'abord la **Simulation** (aucune écriture AD) pour valider chaque ligne.
3. Confirmez l'exécution du lot : en cas d'échec en cours de lot, la plateforme applique une compensation applicative et journalise chaque étape.

### 3.6 Échéances et expirations (`/expirations`)
- **Planifier :** choisissez un groupe, un membre actif, une date/heure de fin et un motif. Un préavis est envoyé automatiquement 7 jours avant l'échéance.
- **Prolonger ou annuler :** dans le panneau dédié, sélectionnez l'échéance active, choisissez une nouvelle date postérieure (pour prolonger et réarmer le préavis) ou cliquez sur **Annuler l'expiration** avec un motif obligatoire (l'adhésion AD est conservée).

---

## 4. Guides par module — Phase 2 (Gouvernance Entra ID)

### 4.1 Rôles PIM, paquets d'accès et groupes Cloud (`/roles-entra`)
- **Activation PIM (REQ-08) :** sélectionnez votre rôle éligible, choisissez la durée (1 à 8 h par défaut, plafonnée au minimum entre `Guichet:Entra:MaxActivationHours` et le plafond propre à l'éligibilité du rôle), renseignez le **numéro de ticket**, la **justification** et confirmez le **MFA**. Toute demande sur un rôle non éligible est rejetée et auditée en `"refus"`. L'expiration est affichée en **heure locale et UTC**, et l'événement est transmis au SIEM.
- **Blocage des accès permanents (REQ-12) :** par défense en profondeur, toute tentative d'attribution permanente (`IsPermanentAttempt`) est automatiquement bloquée (alerte SIEM `Critical`), sauf pour les comptes de secours explicitement déclarés dans `Guichet:Entra:BreakGlassAccounts`, qui exigent un **numéro de ticket** et une **justification** (sans requérir de confirmation MFA interactive) et émettent une alerte SIEM `High`.
- **Paquets d'accès (REQ-09) :** sélectionnez un paquet publié et saisissez votre justification pour soumettre la demande à *Entitlement Management*.
- **Protection des groupes hybrides (REQ-10) :** un groupe marqué **Synchronisé AD** ne peut jamais être modifié côté cloud ; le guichet bloque l'opération et affiche un lien direct vers `/groupes` (module AD). Seuls les groupes **Entra Cloud** peuvent être modifiés ici.

### 4.2 Revues d'accès périodiques (`/revues-acces`)
- **Propriétaire :** saisissez une justification, puis cliquez sur **Certifier** ou **Révoquer** pour chaque accès examiné.
- **Preuves d'audit :** cliquez sur **Exporter les preuves CSV** pour télécharger un fichier UTF-8 (avec BOM, compatible Excel) contenant toutes les décisions.

---

## 5. Audit et Administration

### 5.1 Registre d'audit (`/audit` — Auditeur uniquement)
- Filtrez par acteur, groupe, plage de dates, action ou résultat (affichage paginé par 50 lignes, heures locales + UTC).
- Cliquez sur **Vérifier l'intégrité** pour recalculer la chaîne cryptographique SHA-256 du registre immuable.
- Cliquez sur **Exporter CSV** pour télécharger les événements filtrés (les formules Excel sont neutralisées par sécurité).

### 5.2 Administration (`/administration` — Gouvernance)
- Consultez l'état en direct des sondes `/health/ready`, la configuration active sans secrets (y compris le fuseau horaire `Guichet:TimeZone`) et les derniers événements SIEM.
- Les **Propriétaires** peuvent déclencher une sauvegarde vérifiée à la demande ou vider le cache annuaire AD.
