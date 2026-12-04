# Strong-name key helpers, dot-sourced by new-key.ps1 and release.ps1. Never prints key material.
# Formats: a key pair (.snk) is a CryptoAPI PRIVATEKEYBLOB; a public key file (sn -p format) is the strong-name public key:
# SigAlgId (CALG_RSA_SIGN) + HashAlgId (CALG_SHA1) + blob length + PUBLICKEYBLOB.

function Get-ReversedBytes([byte[]]$Bytes) { $c = [byte[]]$Bytes.Clone(); [Array]::Reverse($c); return , $c }

function Get-PaddedBytes([byte[]]$Bytes, [int]$Length) {
    if ($Bytes.Length -ge $Length) { return , $Bytes }
    $r = New-Object byte[] $Length
    [Array]::Copy($Bytes, 0, $r, $Length - $Bytes.Length, $Bytes.Length)
    return , $r
}

function ConvertTo-StrongNamePublicKey([byte[]]$PublicKeyBlob) {
    $ms = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter($ms)
    $w.Write([uint32]0x00002400); $w.Write([uint32]0x00008004); $w.Write([uint32]$PublicKeyBlob.Length); $w.Write($PublicKeyBlob)
    $w.Flush()
    return , $ms.ToArray()
}

# Returns @{ PrivateBlob = [byte[]]; PublicKey = [byte[]] } for a new 2048-bit RSA key pair.
function New-StrongNameKeyPair {
    $rsa = [System.Security.Cryptography.RSA]::Create(2048)
    try { $p = $rsa.ExportParameters($true) } finally { $rsa.Dispose() }
    $exp = Get-ReversedBytes (Get-PaddedBytes $p.Exponent 4)   # little-endian DWORD
    $modulus = Get-ReversedBytes (Get-PaddedBytes $p.Modulus 256)

    $ms = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter($ms)
    $w.Write([byte[]](0x07, 0x02, 0x00, 0x00)); $w.Write([uint32]0x00002400); $w.Write([uint32]0x32415352)  # PRIVATEKEYBLOB, CALG_RSA_SIGN, "RSA2"
    $w.Write([uint32]2048); $w.Write($exp); $w.Write($modulus)
    foreach ($part in @($p.P, $p.Q, $p.DP, $p.DQ, $p.InverseQ)) { $w.Write([byte[]](Get-ReversedBytes (Get-PaddedBytes $part 128))) }
    $w.Write([byte[]](Get-ReversedBytes (Get-PaddedBytes $p.D 256)))
    $w.Flush()
    $private = $ms.ToArray()
    return @{ PrivateBlob = $private; PublicKey = (Get-StrongNamePublicKeyFromKeyPair $private) }
}

# Derives the strong-name public key (sn -p format) from a key pair blob (.snk).
function Get-StrongNamePublicKeyFromKeyPair([byte[]]$KeyPair) {
    if ($KeyPair.Length -lt 20 -or $KeyPair[0] -ne 0x07 -or [BitConverter]::ToUInt32($KeyPair, 8) -ne 0x32415352) {
        throw 'Not a strong-name key pair (expected a PRIVATEKEYBLOB with an RSA2 header).'
    }
    $bits = [BitConverter]::ToUInt32($KeyPair, 12)
    $len = 20 + $bits / 8   # BLOBHEADER(8) + magic(4) + bitlen(4) + pubexp(4) + modulus
    $public = [byte[]]$KeyPair[0..($len - 1)]
    $public[0] = 0x06                                                       # PUBLICKEYBLOB
    [Array]::Copy([BitConverter]::GetBytes([uint32]0x31415352), 0, $public, 8, 4)  # "RSA1"
    return , (ConvertTo-StrongNamePublicKey $public)
}

# Public key token = last 8 bytes of SHA-1(public key), reversed, as lowercase hex.
function Get-PublicKeyToken([byte[]]$PublicKey) {
    $sha1 = [System.Security.Cryptography.SHA1]::Create()
    try { $hash = $sha1.ComputeHash($PublicKey) } finally { $sha1.Dispose() }
    return ([BitConverter]::ToString((Get-ReversedBytes $hash[($hash.Length - 8)..($hash.Length - 1)])) -replace '-', '').ToLowerInvariant()
}
