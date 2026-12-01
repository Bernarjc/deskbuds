<#
.SYNOPSIS
  Gera o pacote MSIX do DeskBuds para a Microsoft Store (x64 + ARM64 num .msixbundle).

.DESCRIPTION
  Sem parâmetros, gera um pacote de TESTE LOCAL (identidade fictícia), que pode ser instalado
  nesta máquina com -Install. Para enviar à Store, informe a identidade reservada no Partner Center
  (Gerenciamento de produto > Identidade do produto):

    .\tools\build-store.ps1 -IdentityName "12345Fulano.DeskBuds" `
                            -Publisher "CN=XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX" `
                            -PublisherDisplayName "Bernardino JC"

  O pacote para a Store vai sem assinatura: a Store assina na publicação.
  O manifesto original é restaurado ao final.

.PARAMETER Install
  Assina o pacote x64 de teste com um certificado "CN=DeskBuds Local Test" (criado no repositório
  de certificados do usuário) e o instala. Na primeira vez pede elevação (UAC) para confiar nesse
  certificado em Pessoas Confiáveis da máquina. Para desfazer:
    Get-AppxPackage DeskBuds.Local | Remove-AppxPackage
    certlm.msc > Pessoas Confiáveis > Certificados > remover "DeskBuds Local Test"
    certmgr.msc > Pessoal > Certificados > remover "DeskBuds Local Test"
#>
[CmdletBinding()]
param(
    [string]$IdentityName = 'DeskBuds.Local',
    [string]$Publisher = 'CN=DeskBuds Local Test',
    [string]$PublisherDisplayName = 'Bernardino JC',
    [ValidateSet('x64', 'arm64')]
    [string[]]$Platforms = @('x64', 'arm64'),
    [switch]$Install
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\DeskBuds.App\DeskBuds.App.csproj'
$manifestPath = Join-Path $root 'src\DeskBuds.App\Package.appxmanifest'
$outRoot = Join-Path $root 'artifacts\store'
$packagesDir = Join-Path $outRoot 'packages'
$uploadDir = Join-Path $outRoot 'upload'

$isLocal = $IdentityName -eq 'DeskBuds.Local'
if (-not $isLocal -and $Publisher -eq 'CN=DeskBuds Local Test') {
    throw 'Para a Store, informe também o -Publisher reservado no Partner Center (CN=...).'
}

# Versão: Directory.Build.props (0.1.2) -> 0.1.2.0 (a Store exige o último número 0).
[xml]$props = Get-Content (Join-Path $root 'Directory.Build.props') -Raw
$version = ($props.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Versão inesperada em Directory.Build.props: $version" }
$packageVersion = "$version.0"

# makeappx/signtool do pacote NuGet Microsoft.Windows.SDK.BuildTools (já restaurado pelo build).
function Find-SdkTool([string]$name) {
    $tool = Get-ChildItem (Join-Path $env:USERPROFILE '.nuget\packages\microsoft.windows.sdk.buildtools') `
        -Recurse -Filter $name | Where-Object { $_.FullName -match '\\x64\\' } |
        Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $tool) { throw "$name não encontrado. Rode um dotnet build do app antes." }
    return $tool.FullName
}
$makeAppx = Find-SdkTool 'makeappx.exe'

$originalBytes = [IO.File]::ReadAllBytes($manifestPath)
$original = [Text.Encoding]::UTF8.GetString($originalBytes).TrimStart([char]0xFEFF)
function Set-Attr([string]$text, [string]$name, [string]$value) {
    $escaped = [Security.SecurityElement]::Escape($value)
    $pattern = '(<Identity[^>]*?\s' + $name + '=")[^"]*(")'
    if ($text -notmatch $pattern) { throw "Atributo $name não encontrado no manifesto." }
    return [regex]::Replace($text, $pattern, { param($m) $m.Groups[1].Value + $escaped + $m.Groups[2].Value })
}

try {
    $patched = Set-Attr $original 'Name' $IdentityName
    $patched = Set-Attr $patched 'Publisher' $Publisher
    $patched = Set-Attr $patched 'Version' $packageVersion
    $patched = [regex]::Replace($patched, '<PublisherDisplayName>[^<]*</PublisherDisplayName>',
        "<PublisherDisplayName>$([Security.SecurityElement]::Escape($PublisherDisplayName))</PublisherDisplayName>")
    [IO.File]::WriteAllText($manifestPath, $patched, (New-Object Text.UTF8Encoding($false)))

    if (Test-Path $outRoot) { Remove-Item $outRoot -Recurse -Force }
    New-Item -ItemType Directory -Force $packagesDir, $uploadDir | Out-Null

    foreach ($platform in $Platforms) {
        Write-Host "==> Gerando MSIX $packageVersion ($platform)" -ForegroundColor Cyan
        $appxDir = Join-Path $outRoot "build-$platform\"
        & dotnet publish $project -c Release "-p:Platform=$platform" -r "win-$platform" `
            -p:DeskBudsStore=true "-p:AppxPackageDir=$appxDir" -nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "Falha no build ($platform)." }
        $msix = Get-ChildItem $appxDir -Recurse -Filter '*.msix' | Select-Object -First 1
        if (-not $msix) { throw "MSIX não gerado ($platform)." }
        Copy-Item $msix.FullName (Join-Path $packagesDir "DeskBuds_${packageVersion}_$platform.msix")
    }

    $bundle = Join-Path $uploadDir "DeskBuds_$packageVersion.msixbundle"
    Write-Host "==> Montando $bundle" -ForegroundColor Cyan
    & $makeAppx bundle /o /d $packagesDir /p $bundle /bv $packageVersion | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Falha ao montar o .msixbundle.' }
}
finally {
    [IO.File]::WriteAllBytes($manifestPath, $originalBytes)
}

Get-ChildItem $packagesDir, $uploadDir -File | ForEach-Object {
    $hash = (Get-FileHash $_.FullName -Algorithm SHA256).Hash
    '{0,-40} {1,8:N1} MB  {2}' -f $_.Name, ($_.Length / 1MB), $hash
}

if ($isLocal) {
    Write-Host 'Pacote de TESTE LOCAL (identidade fictícia): não envie este à Store.' -ForegroundColor Yellow
}
else {
    Write-Host "Envie à Store: $bundle" -ForegroundColor Green
}

if ($Install) {
    if (-not $isLocal) { throw '-Install é só para o pacote de teste local.' }
    $subject = 'CN=DeskBuds Local Test'
    $cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $subject -and $_.NotAfter -gt (Get-Date) } |
        Select-Object -First 1
    if (-not $cert) {
        Write-Host "==> Criando certificado de teste $subject" -ForegroundColor Cyan
        $cert = New-SelfSignedCertificate -Type Custom -Subject $subject -KeyUsage DigitalSignature `
            -FriendlyName 'DeskBuds Local Test' -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddYears(2) `
            -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
    }

    $trusted = Get-ChildItem Cert:\LocalMachine\TrustedPeople | Where-Object { $_.Thumbprint -eq $cert.Thumbprint }
    if (-not $trusted) {
        $cer = Join-Path $outRoot 'DeskBuds-Local-Test.cer'
        Export-Certificate -Cert $cert -FilePath $cer | Out-Null
        Write-Host '==> Confiando no certificado de teste (o Windows vai pedir permissão)' -ForegroundColor Cyan
        $command = "Import-Certificate -FilePath '$cer' -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null"
        $process = Start-Process powershell -Verb RunAs -Wait -PassThru `
            -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', $command)
        if ($process.ExitCode -ne 0) { throw 'O certificado de teste não foi confiado.' }
    }

    $x64 = Join-Path $packagesDir "DeskBuds_${packageVersion}_x64.msix"
    $signed = Join-Path $outRoot "DeskBuds_${packageVersion}_x64-teste-assinado.msix"
    Copy-Item $x64 $signed -Force
    & (Find-SdkTool 'signtool.exe') sign /fd SHA256 /sha1 $cert.Thumbprint /s My $signed | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Falha ao assinar o pacote de teste.' }

    Write-Host "==> Instalando $signed" -ForegroundColor Cyan
    Add-AppxPackage -Path $signed -ForceApplicationShutdown
    Get-AppxPackage -Name $IdentityName | Select-Object Name, Version, InstallLocation
}
