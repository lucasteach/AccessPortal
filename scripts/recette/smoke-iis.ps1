[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$BaseUrl,

    [string]$WebConfigPath = (Join-Path $PSScriptRoot "../../src/Guichet.Acces.Web/web.config"),

    [string]$ExpectedDisplayName = "",

    [string]$ExpectedGroup = "",

    [System.Management.Automation.PSCredential]$Credential,

    [string]$EvidencePath = "",

    [switch]$ExpectAccessDenied,

    [switch]$ConfigOnly,

    [int]$TimeoutSeconds = 20
)

$ErrorActionPreference = "Stop"

Add-Type -AssemblyName System.Net.Http

$script:Passed = 0
$script:Failed = 0
$script:Evidence = [System.Collections.Generic.List[string]]::new()

$BaseUri = [Uri]($BaseUrl.TrimEnd("/") + "/")
$script:TimeoutSeconds = $TimeoutSeconds
$script:EvidencePath = $EvidencePath
$script:Credential = $Credential

function Test-Content {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Text,

        [Parameter(Mandatory = $true)]
        [string]$Value,

        [StringComparison]$Comparison = [StringComparison]::Ordinal
    )

    return $Text.IndexOf($Value, $Comparison) -ge 0
}

function Add-Result {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Name,

        [Parameter(Mandatory = $true)]
        [bool]$Passed,

        [string]$Detail = ""
    )

    if ($Passed) {
        $script:Passed++
        $line = "PASS  $Name"
    }
    else {
        $script:Failed++
        $line = "FAIL  $Name"
    }

    if ($Detail) {
        $line = "$line — $Detail"
    }

    Write-Output $line
    $script:Evidence.Add($line)
}

function Invoke-HttpRequest {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,

        [Parameter(Mandatory = $true)]
        [bool]$UseDefaultCredentials
    )

    $handler = [System.Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $handler.UseCookies = $false

    if ($UseDefaultCredentials -and $null -ne $script:Credential) {
        $cache = [System.Net.CredentialCache]::new()
        $cache.Add($BaseUri, "NTLM", $script:Credential)
        $handler.Credentials = $cache
    }
    else {
        $handler.UseDefaultCredentials = $UseDefaultCredentials
    }

    $client = [System.Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds($script:TimeoutSeconds)
    $client.DefaultRequestHeaders.UserAgent.ParseAdd("GuichetRecette/1.0")

    try {
        $uri = [Uri]::new($BaseUri, $Path.TrimStart("/"))
        $response = $client.GetAsync($uri).GetAwaiter().GetResult()

        $body = ""
        if ($null -ne $response.Content) {
            $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        }

        $location = ""
        if ($null -ne $response.Headers.Location) {
            $location = $response.Headers.Location.ToString()
        }

        $authSchemes = @(
            $response.Headers.WwwAuthenticate |
                ForEach-Object { $_.Scheme } |
                Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
        )

        [pscustomobject]@{
            StatusCode   = [int]$response.StatusCode
            Body         = $body
            Location     = $location
            AuthSchemes  = $authSchemes
        }
    }
    finally {
        $client.Dispose()
    }
}

function Test-WebConfig {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        Add-Result "web.config publié" $false "fichier introuvable : $Path"
        return
    }

    [xml]$config = Get-Content -LiteralPath $Path -Raw

    $windows = $config.SelectSingleNode(
        "//system.webServer/security/authentication/windowsAuthentication")
    Add-Result "web.config active Windows Authentication" (
        $null -ne $windows -and [string]::Equals($windows.enabled, "true", [StringComparison]::OrdinalIgnoreCase)
    )

    $anonymous = $config.SelectSingleNode(
        "//system.webServer/security/authentication/anonymousAuthentication")
    Add-Result "web.config refuse les anonymes" (
        $null -ne $anonymous -and [string]::Equals($anonymous.enabled, "false", [StringComparison]::OrdinalIgnoreCase)
    )

    Add-Result "web.config délègue Kerberos au compte du pool" (
        $null -ne $windows -and [string]::Equals($windows.useAppPoolCredentials, "true", [StringComparison]::OrdinalIgnoreCase)
    ) -Detail "useAppPoolCredentials=true (SPN porté par le gMSA)"

    $aspNetCore = $config.SelectSingleNode("//system.webServer/aspNetCore")
    Add-Result "web.config utilise l'hébergement in-process" (
        $null -ne $aspNetCore -and [string]::Equals($aspNetCore.hostingModel, "inprocess", [StringComparison]::OrdinalIgnoreCase)
    )
}

function Complete-Run {
    $summary = "Résultat : $script:Passed réussite(s), $script:Failed échec(s)"
    Write-Output ""
    Write-Output $summary
    $script:Evidence.Add($summary)

    if ($script:EvidencePath) {
        $directory = Split-Path -Parent $script:EvidencePath
        if ($directory -and -not (Test-Path -LiteralPath $directory)) {
            New-Item -ItemType Directory -Path $directory -Force | Out-Null
        }

        $script:Evidence | Set-Content -LiteralPath $script:EvidencePath -Encoding utf8
        Write-Output "Preuve : $script:EvidencePath"
    }

    if ($script:Failed -gt 0) {
        exit 1
    }
}

Write-Output "Validation IIS/WIA — $BaseUrl"
Write-Output ""

Test-WebConfig -Path $WebConfigPath

if ($ConfigOnly) {
    Complete-Run
    return
}

$anonymousLogin = Invoke-HttpRequest -Path "/connexion" -UseDefaultCredentials $false
Add-Result "Anonyme refusé sur /connexion" (
    $anonymousLogin.StatusCode -eq 401
) "HTTP $($anonymousLogin.StatusCode)"

$negotiationOffered = @(
    $anonymousLogin.AuthSchemes |
        Where-Object { $_ -in @("Negotiate", "NTLM") }
).Count -gt 0
Add-Result "Négociation Windows proposée" $negotiationOffered (
    "en-têtes : $($anonymousLogin.AuthSchemes -join ', ')"
)

$anonymousHome = Invoke-HttpRequest -Path "/" -UseDefaultCredentials $false
Add-Result "Anonyme refusé sur /" (
    $anonymousHome.StatusCode -eq 401
) "HTTP $($anonymousHome.StatusCode)"

$healthLive = Invoke-HttpRequest -Path "/health/live" -UseDefaultCredentials $false
Add-Result "Sonde /health/live anonyme" (
    $healthLive.StatusCode -eq 200 -and (Test-Content -Text $healthLive.Body -Value '"status":"Healthy"')
) "HTTP $($healthLive.StatusCode)"

$healthReady = Invoke-HttpRequest -Path "/health/ready" -UseDefaultCredentials $false
Add-Result "Sonde /health/ready anonyme" (
    $healthReady.StatusCode -eq 200 `
        -and (Test-Content -Text $healthReady.Body -Value '"status":"Healthy"') `
        -and (Test-Content -Text $healthReady.Body -Value '"name":"provisioning"')
) "HTTP $($healthReady.StatusCode)"

$authenticatedLogin = Invoke-HttpRequest -Path "/connexion" -UseDefaultCredentials $true
Add-Result "Session Windows acceptée" (
    $authenticatedLogin.StatusCode -eq 200
) "HTTP $($authenticatedLogin.StatusCode)"

if ($authenticatedLogin.StatusCode -eq 200) {
    $wiaPage = (Test-Content -Text $authenticatedLogin.Body -Value "Connexion requise") `
        -and (Test-Content -Text $authenticatedLogin.Body -Value "Se connecter avec Windows")
    Add-Result "Page de connexion WIA affichée" $wiaPage

    $noUserSelector = -not ($authenticatedLogin.Body -match "Choisir un utilisateur|Sophie Gagnon|Marie-Claude Boisvert")
    Add-Result "Aucun sélecteur d'utilisateurs" $noUserSelector
}

$testLogin = Invoke-HttpRequest -Path "/test/connexion/proprietaire" -UseDefaultCredentials $true
Add-Result "Endpoints de test absents en mode Windows" (
    $testLogin.StatusCode -eq 404
) "HTTP $($testLogin.StatusCode)"

$legacyLogin = Invoke-HttpRequest -Path "/dev/connexion/proprietaire" -UseDefaultCredentials $true
Add-Result "Ancien endpoint de démonstration absent" (
    $legacyLogin.StatusCode -eq 404
) "HTTP $($legacyLogin.StatusCode)"

$homeResponse = Invoke-HttpRequest -Path "/" -UseDefaultCredentials $true

if ($ExpectAccessDenied) {
    Add-Result "Compte sans profil redirigé vers /acces-refuse" (
        $homeResponse.StatusCode -eq 302 -and $homeResponse.Location -match "acces-refuse"
    ) "HTTP $($homeResponse.StatusCode) -> $($homeResponse.Location)"
}
else {
    $homePassed = $homeResponse.StatusCode -eq 200
    $homeDetail = "HTTP $($homeResponse.StatusCode)"
    if ($homeResponse.StatusCode -eq 302 -and $homeResponse.Location -match "acces-refuse") {
        $homeDetail = "compte sans profil applicatif ; vérifier Guichet:Users"
    }
    Add-Result "Accueil accessible avec le compte Windows" $homePassed $homeDetail

    if ($homePassed) {
        Add-Result "Profil applicatif chargé" (
            -not (Test-Content -Text $homeResponse.Body -Value "Invité")
        )

        if ($ExpectedDisplayName) {
            Add-Result "Identité affichée : $ExpectedDisplayName" (
                Test-Content -Text $homeResponse.Body -Value $ExpectedDisplayName -Comparison ([StringComparison]::OrdinalIgnoreCase)
            )
        }

        if ($ExpectedGroup) {
            $groupsResponse = Invoke-HttpRequest -Path "/groupes" -UseDefaultCredentials $true
            Add-Result "Groupes accessibles" (
                $groupsResponse.StatusCode -eq 200
            ) "HTTP $($groupsResponse.StatusCode)"

            if ($groupsResponse.StatusCode -eq 200) {
                Add-Result "Groupe attendu : $ExpectedGroup" (
                    Test-Content -Text $groupsResponse.Body -Value $ExpectedGroup
                )
            }
        }
    }
}

Complete-Run
