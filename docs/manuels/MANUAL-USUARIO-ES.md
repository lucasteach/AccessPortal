# Manual de usuario — Guichet des accès (v3.0)

**Versión** : 3.0  
**Alcance** : Plataforma multi-organización de gobernanza de accesos (Active Directory, Microsoft Entra ID, ITSM, recertificación y evidencias de auditoría)

## 1. Presentación general

*Guichet des accès* permite a cualquier organización (empresa privada, organismo público, salud, educación) delegar y auditar la gestión de accesos con principio de mínimo privilegio:

- **Solicitudes y aprobaciones**: `/demandes` gestiona solicitudes de acceso a **grupos Active Directory** (los *Access Packages* y roles PIM de Microsoft Entra ID se solicitan desde `/roles-entra`), con aprobaciones en modo `Simple` o `Multiniveau` (por ejemplo, responsable directo, propietario del grupo y seguridad TI) y escalamiento automático por vencimiento.
- **Gobernanza Entra ID (`/roles-entra` y `/revues-acces`)**:
  - **Activación PIM (REQ-08)**: valida elegibilidad del usuario, duración acotada al mínimo entre `Guichet:Entra:MaxActivationHours` (1–8 h por defecto) y el límite del rol elegible, número de ticket, justificación y confirmación MFA; los intentos sobre roles no elegibles se rechazan con auditoría `"refus"`.
  - **Bloqueo permanente y Break-Glass (REQ-12)**: por defensa en profundidad, cualquier intento de asignación permanente (`IsPermanentAttempt`) se bloquea con alerta SIEM `Critical`, salvo para cuentas declaradas en `Guichet:Entra:BreakGlassAccounts`, que exigen número de ticket y justificación sin requerir confirmación MFA interactiva y emiten alerta SIEM `High`.
  - **Guarda híbrida (REQ-10)**: los grupos marcados **Synchronisé AD** están bloqueados para modificación en la nube (con redirección a `/groupes`); solo los grupos marcados **Entra Cloud** pueden modificarse en el módulo Entra.
- **Segregación de funciones (SoD)** preventiva en creación y aprobación en modo `Avertissement` o `Blocage`, con registro en auditoría y envío al SIEM.
- **Integración ITSM opcional** (*ServiceNow* y *Jira Service Management*) para validar tickets de cambio/incidente y publicar notas automáticas de auditoría sin bloquear el registro interno.
- **Campañas periódicas de recertificación** con decisiones `Maintenir` / `Revoquer` y revocación automática opcional al vencer sin respuesta.
- **Dossiers de evidencia firmados** (`/compliance/dossier.zip`, política `GuichetAuditor`, límite `export` de 20 req/min) con reporte PDF, manifiesto JSON, verificación de integridad SHA-256 de `audit_entries` y firma digital opcional con certificado X.509 local.
- **Idiomas y marca blanca multi-nodo**: soporte nativo en francés (`FR`), inglés (`EN`) y español (`ES`) con personalización visual compartida en base de datos (nombre de organización, logos modo claro `/branding/logo` y oscuro `/branding/logo-dark` accesibles bajo `GuichetUser`, paleta primaria/acento, pie de página y mensaje de bienvenida).

## 2. Roles de la plataforma

| Rol | Permisos principales |
| --- | --- |
| `Demandeur` | Consultar el tablero, enviar solicitudes de acceso y seguir su estado. |
| `Approbateur` | Aprobar o rechazar solicitudes asignadas en flujos simples o multinivel. |
| `Proprietaire` | Administrar los miembros de sus grupos delegados, programar expiraciones y ejecutar recertificaciones. |
| `Auditeur` | Consultar el registro inmutable `audit_entries`, verificar la cadena SHA-256 y descargar dossiers firmados de cumplimiento. |

## 3. Alta disponibilidad y despliegue moderno

La versión 3.0 admite ejecución en **SQLite WAL**, **SQL Server** y **PostgreSQL** con bloqueos distribuidos en base de datos (`IDistributedLeaseStore` / `distributed_leases`) para los 5 trabajadores en segundo plano, claves *DataProtection* compartidas en base de datos (conservando DPAPI en despliegues IIS de instancia única), despliegue oficial en contenedores **Docker Linux (.NET 10)** no privilegiados y autenticación dual **Windows (WIA/Kerberos)** u **OIDC / Entra ID SSO (PKCE)** opcional (`/connexion/oidc` y `/deconnexion/oidc`).
