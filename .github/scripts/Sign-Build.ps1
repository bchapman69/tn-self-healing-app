# Signs the published exe and every script in the given folders (playbooks and installer) with the certificate Import-SigningCertificate loaded.
param(
    [Parameter(Mandatory)][string]$Exe,
    [Parameter(Mandatory)][string[]]$ScriptsDir
)
$ErrorActionPreference = 'Stop'
$timestamp = 'http://timestamp.digicert.com'
$cert = Get-Item "Cert:\CurrentUser\My\$($env:TNSH_THUMBPRINT)"

$signtool = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin' -Recurse -Filter signtool.exe |
    Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1
if (-not $signtool) { throw 'signtool.exe not found on the runner.' }

& $signtool.FullName sign /sha1 $cert.Thumbprint /fd SHA256 /tr $timestamp /td SHA256 $Exe
if ($LASTEXITCODE -ne 0) { throw "signtool failed with exit code $LASTEXITCODE" }

$signed = @()
foreach ($script in @(Get-ChildItem -LiteralPath $ScriptsDir -Filter *.ps1)) {
    $result = Set-AuthenticodeSignature -FilePath $script.FullName -Certificate $cert -HashAlgorithm SHA256 -TimestampServer $timestamp
    if (-not $result.SignerCertificate -or $result.SignerCertificate.Thumbprint -ne $cert.Thumbprint) {
        throw "Signing $($script.Name) failed: $($result.StatusMessage)"
    }
    if (-not $result.TimeStamperCertificate) { throw "$($script.Name) was signed without a timestamp." }
    $signed += $script.Name
}

$exeSignature = Get-AuthenticodeSignature -FilePath $Exe
if (-not $exeSignature.SignerCertificate -or $exeSignature.SignerCertificate.Thumbprint -ne $cert.Thumbprint) {
    throw "The exe signature does not carry the expected certificate: $($exeSignature.StatusMessage)"
}

if (-not $exeSignature.TimeStamperCertificate) { throw 'The exe was signed without a timestamp.' }

Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value @(
    '### Signing', '',
    "Signed the exe and $($signed.Count) script(s) with certificate $($cert.Thumbprint), timestamped. The exe pins this thumbprint.")
