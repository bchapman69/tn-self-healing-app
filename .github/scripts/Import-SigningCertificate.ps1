# Loads the code-signing certificate from the environment into the current user's store and
# exports its thumbprint for the later steps. The password and the PFX are never printed.
$ErrorActionPreference = 'Stop'

$pfxPath = Join-Path $env:RUNNER_TEMP 'tnsh-signing.pfx'
[IO.File]::WriteAllBytes($pfxPath, [Convert]::FromBase64String($env:TNSH_SIGNING_PFX_BASE64))
$password = ConvertTo-SecureString -String $env:TNSH_SIGNING_PASSWORD -AsPlainText -Force
$cert = Import-PfxCertificate -FilePath $pfxPath -CertStoreLocation Cert:\CurrentUser\My -Password $password
if (-not $cert.HasPrivateKey) { throw 'The signing certificate has no private key.' }

"TNSH_THUMBPRINT=$($cert.Thumbprint)" | Add-Content -LiteralPath $env:GITHUB_ENV
Write-Host "Loaded signing certificate with thumbprint $($cert.Thumbprint)"
