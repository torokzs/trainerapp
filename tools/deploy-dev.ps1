#Requires -Version 7.4
<#
.SYNOPSIS
    Code-only deployment of TrainerApp to the existing dev App Service.
.DESCRIPTION
    Runs the tests, publishes a Release build of the committed code, signs in with a temporary
    Azure CLI profile, copies the live SQLite database to a timestamped backup next to itself,
    zip-deploys the build and smoke-tests the site. The Bicep template is never deployed.
    Everyone has to sign in with Strava again after the restart. -AppSetting NAME=value pairs are applied in the
    same session, before the package, so personal settings never need to live in the repository.
.EXAMPLE
    ./tools/deploy-dev.ps1 -Tenant <tenant-id> -Dotnet "$env:LOCALAPPDATA\trainerapp-sdk9\dotnet.exe"
.EXAMPLE
    ./tools/deploy-dev.ps1 -AppSetting 'Gift__Name=<name>', 'Gift__ClaimCode=<random code>'
.EXAMPLE
    ./tools/deploy-dev.ps1 -SmokeTestOnly
#>
[CmdletBinding()]
param(
    [string]$ResourceGroup = 'rg-trainerapp-dev',
    [string]$App = 'ta-dev-api52kum',
    [string]$Tenant,
    [string]$Dotnet = 'dotnet',
    [switch]$UseDeviceCode,
    [switch]$SkipBackup,
    [string[]]$AppSetting = @(),
    [switch]$SmokeTestOnly
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path $PSScriptRoot -Parent

function Test-Site([string]$BaseUrl) {
    $http = [Net.Http.HttpClient]::new([Net.Http.HttpClientHandler]@{ AllowAutoRedirect = $false; UseCookies = $false })
    $http.Timeout = [TimeSpan]::FromSeconds(100)
    try {
        $get = { param($path) $http.GetAsync("$BaseUrl$path").GetAwaiter().GetResult() }
        $deadline = (Get-Date).AddMinutes(5)
        while ($true) {
            $landing = try { & $get '/' } catch { $null }
            if ($landing.StatusCode -eq 200 -or (Get-Date) -gt $deadline) { break }
            Start-Sleep -Seconds 10
        }
        $html = $landing ? $landing.Content.ReadAsStringAsync().GetAwaiter().GetResult() : ''
        $title = [Net.WebUtility]::HtmlDecode(([regex]::Match($html, '<title>(.*?)</title>', 'Singleline')).Groups[1].Value).Trim()
        $callback = [uri]::EscapeDataString("$BaseUrl/strava/callback")
        $rows = foreach ($check in @(
                @{ Path = '/'; Status = 200; Ok = { $title -match '^(Training calendar|Edzésnaptár) — TrainerApp$' -and $html.Contains('setup-checklist') }; Detail = { $title } }
                @{ Path = '/goals'; Status = 200 }
                @{ Path = '/goals/method'; Status = 200 }
                @{ Path = '/plan'; Status = 200 }
                @{ Path = '/activities'; Status = 200 }
                @{ Path = '/account'; Status = 302 }
                @{ Path = '/strava/login'; Status = 302
                    Ok = { $location.StartsWith('https://www.strava.com/oauth/authorize?') -and $location.Contains("redirect_uri=$callback&") }
                    Detail = { $location -replace '([?&]state=)[^&]+', '$1…' } })) {
            $response = try { & $get $check.Path } catch { $null }
            $location = "$(${response}?.Headers.Location?.OriginalString)"
            $ok = [int]${response}?.StatusCode -eq $check.Status -and (-not $check.Ok -or (& $check.Ok))
            [pscustomobject]@{ Path = $check.Path; Expected = $check.Status; Actual = [int]${response}?.StatusCode; Ok = $ok
                Detail = $check.Detail ? (& $check.Detail) : $location }
        }
        $rows | Format-Table -AutoSize | Out-Host
        if ($rows.Where({ -not $_.Ok })) { throw "Smoke test failed for $BaseUrl" }
        Write-Host "Smoke test passed for $BaseUrl"
    } finally { $http.Dispose() }
}

$badSetting = $AppSetting | Where-Object { $_ -notmatch '^[A-Za-z][A-Za-z0-9_.-]*=.+' } | Select-Object -First 1
if ($badSetting) { throw "Use -AppSetting NAME=value; '$($badSetting.Split('=')[0])' has no name or value." }

if ($SmokeTestOnly) { Test-Site "https://$App.azurewebsites.net"; return }

$saved = @{ AZURE_CONFIG_DIR = $env:AZURE_CONFIG_DIR; AZURE_CORE_LOGIN_EXPERIENCE_V2 = $env:AZURE_CORE_LOGIN_EXPERIENCE_V2 }
$work = Join-Path ([IO.Path]::GetTempPath()) ('trainerapp-deploy-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$signedIn = $false
try {
    if (git -C $root status --porcelain) { throw 'Commit your changes first so that the deployment matches a commit.' }
    $commit = git -C $root rev-parse --short HEAD
    Write-Host "Testing and publishing $commit for $App ($ResourceGroup)"
    & $Dotnet test (Join-Path $root 'tests/TrainerApp.Tests.csproj') -c Release --nologo
    $publish = Join-Path $work 'publish'
    $zip = Join-Path $work 'trainerapp.zip'
    & $Dotnet publish (Join-Path $root 'trainerapp.csproj') -c Release -o $publish --nologo
    Add-Type -AssemblyName System.IO.Compression.ZipFile
    [IO.Compression.ZipFile]::CreateFromDirectory($publish, $zip)

    # A throwaway CLI profile: the default one is untouched and the tokens are deleted afterwards.
    $env:AZURE_CONFIG_DIR = Join-Path $work 'azure'
    $env:AZURE_CORE_LOGIN_EXPERIENCE_V2 = 'off'
    $login = @('login', '--output', 'none')
    if ($Tenant) { $login += '--tenant', $Tenant }
    if ($UseDeviceCode) { $login += '--use-device-code' }
    $signedIn = $true
    az @login
    $subscription = az account list --query '[].id' -o tsv | Where-Object {
        try { az webapp show --subscription $_ -g $ResourceGroup -n $App --query id -o tsv 2>$null } catch { $null }
    } | Select-Object -First 1
    if (-not $subscription) { throw "Web app $App was not found in $ResourceGroup for this account; sign in to the right -Tenant." }
    $target = @('--subscription', $subscription, '-g', $ResourceGroup, '-n', $App)
    $site = az webapp show @target --query '{host:defaultHostName, scm:enabledHostNames[?contains(@, ''.scm.'')] | [0]}' -o json | ConvertFrom-Json
    $setting = { param($name) az webapp config appsettings list @target --query "[?name=='$name'].value | [0]" -o tsv }
    if ((& $setting 'SCM_DO_BUILD_DURING_DEPLOYMENT') -in 'true', '1') { throw 'SCM_DO_BUILD_DURING_DEPLOYMENT is on, but this script deploys a built package.' }
    $db = [regex]::Match("$(& $setting 'ConnectionStrings__DefaultConnection')", 'Data Source=([^;]+)').Groups[1].Value.Trim()
    if ($db -notmatch '^/home(/\w[\w.-]*)+$' -or $db.StartsWith('/home/site/wwwroot/')) {
        throw "Unexpected database path '$db'; a zip deployment must not replace the database."
    }

    if ($SkipBackup) { Write-Warning 'Deploying without a database backup.' }
    else {
        # Kudu runs argv directly, so invoke Bash explicitly for the backup script.
        $dir = $db.Substring(0, $db.LastIndexOf('/'))
        $command = "f=$($db.Substring($dir.Length + 1)); s=$(Get-Date -Format 'yyyyMMdd-HHmmss'); " +
            'if [ ! -f $f ]; then echo NO_DATABASE; exit 0; fi; ' +
            'if command -v sqlite3 >/dev/null 2>&1; then sqlite3 $f .backup\ $f.bak-$s || exit 4; ' +
            'else for x in $f $f-wal $f-shm; do [ ! -f $x ] || cp -p $x $x.bak-$s || exit 5; done; fi; ls -l $f*.bak-$s'
        $body = Join-Path $work 'backup.json'
        @{ command = "bash -c `"$command`""; dir = $dir } | ConvertTo-Json -Compress | Set-Content $body -Encoding utf8NoBOM
        $result = az rest --method post --url "https://$($site.scm ?? "$App.scm.azurewebsites.net")/api/command" `
            --resource 'https://management.core.windows.net/' --headers 'Content-Type=application/json' --body "@$body" -o json | ConvertFrom-Json
        if ($result.ExitCode -ne 0) { throw "Database backup failed ($($result.ExitCode)): $($result.Error)" }
        Write-Host ("$($result.Output)".Trim())
        Write-Warning "The backup holds the same personal and legacy Strava data as $db. Keep it restricted, delete it when it is no longer needed and include it in the docs/strava-retention.md review."
    }

    if ($AppSetting) {
        # Values are never echoed: the CLI would print every setting, secrets included.
        az webapp config appsettings set @target --settings @AppSetting --output none
        Write-Host "Applied app settings: $(($AppSetting | ForEach-Object { $_.Split('=')[0] }) -join ', ')"
    }
    Write-Host "Deploying $commit to $App"
    az webapp deploy @target --src-path $zip --type zip --output none
    Test-Site "https://$($site.host)"
} finally {
    if ($signedIn) { try { az logout --output none 2>$null } catch { } }
    foreach ($name in $saved.Keys) {
        if ($null -eq $saved[$name]) { Remove-Item "env:$name" -ErrorAction SilentlyContinue } else { Set-Item "env:$name" $saved[$name] }
    }
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
