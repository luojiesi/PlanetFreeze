# publish.ps1
# Builds publish/build/<namespace>-<name>-<version>.zip with tcli and uploads it to Thunderstore.
# Namespace, name and version come from publish/thunderstore.toml (keep versionNumber in sync with Plugin.cs
# and CHANGELOG.md). The DSPCraftingSpeed team's token is the DPAPI-encrypted file kept in the CraftingSpeed
# repo (git-ignored there); it is handed to tcli through an environment variable and never printed.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$publishDir = Join-Path $repo 'publish'
$tokenFile = Join-Path (Split-Path -Parent $repo) 'DSPCraftingSpeed\publish\DSPCraftingSpeed.token'
$tcli = Join-Path $env:USERPROFILE '.dotnet\tools\tcli.exe'

$toml = Join-Path $publishDir 'thunderstore.toml'
function TomlValue($key) { (Select-String -Path $toml -Pattern "^$key = `"(.+)`"").Matches[0].Groups[1].Value }
$ns = TomlValue 'namespace'
$name = TomlValue 'name'
$version = TomlValue 'versionNumber'
$api = "https://thunderstore.io/api/experimental/package/$ns/$name/"

$live = $null
try { $live = (Invoke-RestMethod $api).latest.version_number } catch { }
if ($live -eq $version) { Write-Output "version $version is already live on Thunderstore - nothing to do"; exit 0 }

dotnet build (Join-Path $repo 'build\PlanetFreeze\PlanetFreeze.csproj') -c Release -nologo -v q | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'build failed' }
Push-Location $publishDir
try { & $tcli build | Out-Null; if ($LASTEXITCODE -ne 0) { throw 'tcli build failed' } } finally { Pop-Location }
$zip = Join-Path $publishDir "build\$ns-$name-$version.zip"
if (-not (Test-Path $zip)) { throw "package not built: $zip" }
Write-Output "built $zip"

if (-not (Test-Path $tokenFile)) { Write-Output "!! token file not found: $tokenFile"; exit 2 }
$secure = ConvertTo-SecureString (Get-Content $tokenFile -Raw).Trim()
$bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
try {
  $env:TCLI_AUTH_TOKEN = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
  Push-Location $publishDir
  try { & $tcli publish --file $zip 2>&1 | ForEach-Object { "$_" -replace 'tss_[A-Za-z0-9_\-\.]+', 'tss_***' } }
  finally { Pop-Location }
} finally {
  [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
  Remove-Item Env:TCLI_AUTH_TOKEN -ErrorAction SilentlyContinue
}

Start-Sleep -Seconds 5
try { Write-Output "Thunderstore now has $ns-$name $((Invoke-RestMethod ($api + "$version/")).version_number)" }
catch { Write-Output "could not verify on Thunderstore yet: $($_.Exception.Message)" }
