#requires -Version 7
# Installs Certum SimplySign Desktop on a Windows runner, logs in with a TOTP code generated from
# the SimplySign seed, waits for the cloud code-signing certificate to appear in the user store and
# writes its thumbprint to GITHUB_ENV as CERTUM_THUMBPRINT. SimplySign has no command-line login,
# so the login dialog is filled in by pasting into it.
#
# Environment:
#   CERTUM_USERNAME     SimplySign account e-mail
#   CERTUM_OTP_URI      otpauth://totp/... URI behind the SimplySign mobile app's QR code
#   CERTUM_THUMBPRINT   optional, SHA-1 thumbprint of the certificate to wait for
$ErrorActionPreference = 'Stop'

$SimplySignVersion = '9.4.4.92'
$MaxLoginAttempts = 3

if (-not $env:CERTUM_USERNAME -or -not $env:CERTUM_OTP_URI) {
    throw 'CERTUM_USERNAME and CERTUM_OTP_URI must both be set.'
}

function ConvertFrom-Base32([string] $Text) {
    $alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'
    $bytes = [System.Collections.Generic.List[byte]]::new()
    [long] $buffer = 0
    $bits = 0
    foreach ($c in $Text.ToUpperInvariant().TrimEnd('=').ToCharArray()) {
        $index = $alphabet.IndexOf($c)
        if ($index -lt 0) {
            continue
        }
        $buffer = (($buffer -shl 5) -bor $index) -band 0xFFFF
        $bits += 5
        if ($bits -ge 8) {
            $bits -= 8
            $bytes.Add([byte](($buffer -shr $bits) -band 0xFF))
        }
    }
    return , $bytes.ToArray()
}

function Get-OtpSettings([string] $Uri) {
    $query = @{}
    foreach ($pair in (($Uri -split '\?', 2)[1] -split '&')) {
        $kv = $pair -split '=', 2
        if ($kv.Count -eq 2) {
            $query[$kv[0].ToLowerInvariant()] = [Uri]::UnescapeDataString($kv[1])
        }
    }
    if (-not $query['secret']) {
        throw 'CERTUM_OTP_URI has no secret parameter.'
    }
    return [pscustomobject]@{
        Key       = ConvertFrom-Base32 $query['secret']
        Algorithm = if ($query['algorithm']) { $query['algorithm'].ToUpperInvariant() } else { 'SHA1' }
        Digits    = if ($query['digits']) { [int] $query['digits'] } else { 6 }
        Period    = if ($query['period']) { [int] $query['period'] } else { 30 }
    }
}

function Get-TotpCode($Otp, [long] $Counter) {
    $counterBytes = [BitConverter]::GetBytes($Counter)
    if ([BitConverter]::IsLittleEndian) {
        [Array]::Reverse($counterBytes)
    }
    $hmac = switch ($Otp.Algorithm) {
        'SHA256' { [System.Security.Cryptography.HMACSHA256]::new($Otp.Key) }
        'SHA512' { [System.Security.Cryptography.HMACSHA512]::new($Otp.Key) }
        default { [System.Security.Cryptography.HMACSHA1]::new($Otp.Key) }
    }
    try {
        $hash = $hmac.ComputeHash($counterBytes)
    }
    finally {
        $hmac.Dispose()
    }
    $offset = $hash[$hash.Length - 1] -band 0x0F
    [long] $binary = (([long]($hash[$offset] -band 0x7F)) -shl 24) -bor ([long]$hash[$offset + 1] -shl 16) -bor ([long]$hash[$offset + 2] -shl 8) -bor [long]$hash[$offset + 3]
    $modulus = [long][Math]::Pow(10, $Otp.Digits)
    return ($binary % $modulus).ToString().PadLeft($Otp.Digits, '0')
}

function Wait-FreshCounter($Otp, [long] $LastCounter) {
    while ($true) {
        $now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
        $counter = [long][Math]::Floor($now / $Otp.Period)
        $remaining = $Otp.Period - ($now % $Otp.Period)
        if ($counter -ne $LastCounter -and $remaining -ge 8) {
            return $counter
        }
        Start-Sleep -Seconds 1
    }
}

function Find-SigningCertificate {
    $wanted = ($env:CERTUM_THUMBPRINT -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()
    $certs = @(Get-ChildItem Cert:\CurrentUser\My | Where-Object {
            $_.HasPrivateKey -and
            $_.NotAfter -gt (Get-Date) -and
            ($_.EnhancedKeyUsageList.ObjectId -contains '1.3.6.1.5.5.7.3.3')
        })
    if ($wanted) {
        return $certs | Where-Object { $_.Thumbprint -eq $wanted } | Select-Object -First 1
    }
    $certs = @($certs | Where-Object { $_.Issuer -match 'Certum' })
    if ($certs.Count -gt 1) {
        throw "More than one Certum code-signing certificate is loaded; set CERTUM_THUMBPRINT to pick one: $($certs.Thumbprint -join ', ')"
    }
    return $certs | Select-Object -First 1
}

function Send-Paste($Shell, [string] $Text) {
    Set-Clipboard -Value $Text
    Start-Sleep -Milliseconds 300
    $Shell.SendKeys('^a')
    $Shell.SendKeys('{DEL}')
    $Shell.SendKeys('^v')
    Start-Sleep -Milliseconds 300
}

$msi = Join-Path $env:RUNNER_TEMP 'SimplySignDesktop.msi'
Invoke-WebRequest "https://files.certum.eu/software/SimplySignDesktop/Windows/$SimplySignVersion/SimplySignDesktop-$SimplySignVersion-64-bit-en.msi" -OutFile $msi
$signature = Get-AuthenticodeSignature $msi
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'Asseco|Certum') {
    throw "SimplySign installer signature check failed: $($signature.Status) $($signature.SignerCertificate.Subject)"
}
$install = Start-Process msiexec.exe -ArgumentList @('/i', "`"$msi`"", '/qn', '/norestart', 'ALLUSERS=1', 'REBOOT=ReallySuppress') -Wait -PassThru
if ($install.ExitCode -notin 0, 3010) {
    throw "SimplySign Desktop install failed with exit code $($install.ExitCode)"
}

$exe = Get-ChildItem $env:ProgramFiles, ${env:ProgramFiles(x86)} -Recurse -Filter 'SimplySignDesktop.exe' -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
if (-not $exe) {
    throw 'SimplySignDesktop.exe not found after install.'
}

$settings = 'HKCU:\Software\Certum\SimplySign'
New-Item -Path $settings -Force | Out-Null
foreach ($entry in @{
        ShowLoginDialogOnStart             = 1
        ShowLoginDialogOnAppRequest        = 1
        RememberLastUserName               = 1
        Autostart                          = 0
        UnregisterCertificatesOnDisconnect = 0
        RememberPINinCSP                   = 1
        ForgetPINinCSPonDisconnect         = 1
        LangID                             = 9
    }.GetEnumerator()) {
    New-ItemProperty -Path $settings -Name $entry.Key -Value $entry.Value -PropertyType DWord -Force | Out-Null
}

$otp = Get-OtpSettings $env:CERTUM_OTP_URI
$shell = New-Object -ComObject WScript.Shell
[long] $lastCounter = -1
$cert = $null

for ($attempt = 1; $attempt -le $MaxLoginAttempts -and -not $cert; $attempt++) {
    Get-Process SimplySignDesktop -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 2
    $process = Start-Process -FilePath $exe -PassThru

    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline) {
        $process.Refresh()
        if ($process.MainWindowHandle -ne 0) {
            break
        }
        Start-Sleep -Milliseconds 500
    }
    if ($process.MainWindowHandle -eq 0) {
        Write-Host "Attempt ${attempt}: SimplySign login window did not open."
        continue
    }
    Start-Sleep -Seconds 3

    $lastCounter = Wait-FreshCounter $otp $lastCounter
    $code = Get-TotpCode $otp $lastCounter
    Write-Host "::add-mask::$code"

    [void] $shell.AppActivate($process.Id)
    Start-Sleep -Milliseconds 500
    Send-Paste $shell $env:CERTUM_USERNAME
    $shell.SendKeys('{TAB}')
    Send-Paste $shell $code
    $shell.SendKeys('{ENTER}')
    Set-Clipboard -Value ' '

    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline -and -not $cert) {
        Start-Sleep -Seconds 2
        $cert = Find-SigningCertificate
    }
    if (-not $cert) {
        Write-Host "Attempt ${attempt}: certificate did not appear after login."
    }
}

if (-not $cert) {
    throw "SimplySign login failed after $MaxLoginAttempts attempts. Repeated rejected codes lock the Certum account, so check CERTUM_USERNAME and CERTUM_OTP_URI before retrying."
}

Write-Host "Signing certificate: $($cert.Subject) ($($cert.Thumbprint)), valid until $($cert.NotAfter.ToString('yyyy-MM-dd'))"
"CERTUM_THUMBPRINT=$($cert.Thumbprint)" | Out-File -FilePath $env:GITHUB_ENV -Append -Encoding utf8
