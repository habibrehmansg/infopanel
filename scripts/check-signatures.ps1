<#
.SYNOPSIS
    Records InfoPanel's own files before they are signed through Bamboo
    (bamboodeploy.com), checks every file that comes back, and lists what is
    still unsigned (issue 184). Windows PowerShell 5.1.

.DESCRIPTION
    Modes:

    -Mode RecordOwn -Root <publish folder> -Record <record.json>
        Selects InfoPanel's own files by name: InfoPanel*.exe and
        InfoPanel*.dll at the root, and directly inside each
        plugins\<name>\ folder; never deeper, so FFmpeg\, runtimes\ and
        third-party files are never selected. Exits 1 when InfoPanel.exe or
        InfoPanel.dll is missing, or when a selected file already has a
        certificate table. Writes each file's path, length and masked SHA-256
        to the record. Under GitHub Actions it also sets the step output
        "files": one path per line, relative to GITHUB_WORKSPACE, with
        forward slashes.

    -Mode RecordFile -File <file> -Record <record.json>
        The same record for one file (the installer).

    -Mode Verify -Record <record.json> [-SameSignerAs <other record.json>]
        For every recorded file, all of these must hold:
          (a) the file is the recorded original, plus 0-7 zero bytes, plus
              the certificate table the security directory points to, which
              ends the file;
          (b) Get-AuthenticodeSignature reports Valid;
          (c) the signature is timestamped;
          (d) every file in the record (and in -SameSignerAs's record, whose
              files are verified too) has the same signer thumbprint;
          (e) the certificate table holds exactly one WIN_CERTIFICATE
              (revision 0x0200, PKCS#7 signed data) and at most 7 zero bytes
              after it; the record holds the PKCS#7 and at most 7 zero bytes
              after it; the PKCS#7 has one signer, whose unsigned attributes
              are only timestamps (no nested signature).
        Prints a table (and, under Actions, adds it to the job summary).
        Exits 1 if any check fails for any file, if the record is empty, or
        if a file is missing or can't be parsed.

    -Mode List -Root <publish folder> [-File <file>]
        Lists every .exe and .dll under the root (recursive), plus the
        optional file, whose signature isn't Valid, then the counts and the
        signers of InfoPanel.exe and of the optional file. To the log and,
        under Actions, to the job summary. Exits 0 unless the arguments are
        wrong.

    The masked SHA-256 is taken over the original file's bytes with the PE
    checksum (4 bytes) and the security directory entry (8 bytes) zeroed:
    signing changes only those two fields and appends the certificate table.

    Exit codes: 0 ok, 1 a check failed, 2 wrong arguments.

.EXAMPLE
    powershell -NoProfile -File scripts\check-signatures.ps1 -Mode RecordOwn -Root InfoPanel\bin\publish\win-x64 -Record $env:RUNNER_TEMP\own.json
    powershell -NoProfile -File scripts\check-signatures.ps1 -Mode Verify -Record $env:RUNNER_TEMP\own.json
#>
param(
    [string]$Mode,
    [string]$Root,
    [string]$File,
    [string]$Record,
    [string]$SameSignerAs
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$InActions = -not [string]::IsNullOrEmpty($env:GITHUB_ACTIONS)

function Exit-Usage([string]$Message) {
    Write-Host "check-signatures: $Message"
    Write-Host 'Usage:'
    Write-Host '  check-signatures.ps1 -Mode RecordOwn  -Root <publish folder> -Record <record.json>'
    Write-Host '  check-signatures.ps1 -Mode RecordFile -File <file> -Record <record.json>'
    Write-Host '  check-signatures.ps1 -Mode Verify     -Record <record.json> [-SameSignerAs <other record.json>]'
    Write-Host '  check-signatures.ps1 -Mode List       -Root <publish folder> [-File <file>]'
    exit 2
}

function Write-Failure([string]$Message) {
    if ($InActions) { Write-Host "::error::$Message" } else { Write-Host "FAIL: $Message" }
}

function Resolve-FullPath([string]$Path) {
    return $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
}

function Get-DisplayPath([string]$Full) {
    if (-not [string]::IsNullOrEmpty($env:GITHUB_WORKSPACE)) {
        $prefix = ([System.IO.Path]::GetFullPath($env:GITHUB_WORKSPACE)).TrimEnd('\', '/') + '\'
        if ($Full.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
            return $Full.Substring($prefix.Length).Replace('\', '/')
        }
    }
    return $Full
}

function Add-Summary([string]$Text) {
    if ($InActions -and -not [string]::IsNullOrEmpty($env:GITHUB_STEP_SUMMARY)) {
        [System.IO.File]::AppendAllText($env:GITHUB_STEP_SUMMARY, $Text, $Utf8NoBom)
    }
}

function ConvertTo-MarkdownCell($Value) {
    if ($null -eq $Value) { return '' }
    return ([string]$Value).Replace('|', '\|').Replace("`r", ' ').Replace("`n", ' ')
}

function ConvertTo-Hex([byte[]]$Hash) {
    return ([System.BitConverter]::ToString($Hash)).Replace('-', '').ToLowerInvariant()
}

function Read-UInt16([byte[]]$Bytes, [long]$Offset) {
    if ($Offset -lt 0 -or $Offset + 2 -gt $Bytes.Length) { throw "offset $Offset is outside the file" }
    return [System.BitConverter]::ToUInt16($Bytes, [int]$Offset)
}

function Read-UInt32([byte[]]$Bytes, [long]$Offset) {
    if ($Offset -lt 0 -or $Offset + 4 -gt $Bytes.Length) { throw "offset $Offset is outside the file" }
    return [System.BitConverter]::ToUInt32($Bytes, [int]$Offset)
}

# The PE fields signing touches: the checksum, and the security directory
# entry (offset and size of the certificate table).
function Get-PeLayout([byte[]]$Bytes) {
    if ($Bytes.Length -lt 64 -or $Bytes[0] -ne 0x4D -or $Bytes[1] -ne 0x5A) { throw 'not a PE file (no MZ header)' }
    [long]$pe = Read-UInt32 $Bytes 0x3C
    if ((Read-UInt32 $Bytes $pe) -ne 0x00004550) { throw 'not a PE file (no PE signature)' }
    [long]$sizeOfOptional = Read-UInt16 $Bytes ($pe + 20)
    [long]$optional = $pe + 24
    $magic = Read-UInt16 $Bytes $optional
    if ($magic -eq 0x10B) {
        [long]$rvaCountAt = $optional + 92
        [long]$securityAt = $optional + 128
    } elseif ($magic -eq 0x20B) {
        [long]$rvaCountAt = $optional + 108
        [long]$securityAt = $optional + 144
    } else {
        throw ('unknown optional header magic 0x{0:X}' -f $magic)
    }
    if ((Read-UInt32 $Bytes $rvaCountAt) -lt 5) { throw 'the optional header has no security directory entry' }
    if ($securityAt + 8 -gt $optional + $sizeOfOptional) { throw 'the security directory entry is outside the optional header' }
    [long]$checksumAt = $optional + 64
    [void](Read-UInt32 $Bytes $checksumAt)
    [long]$certOffset = Read-UInt32 $Bytes $securityAt
    [long]$certSize = Read-UInt32 $Bytes ($securityAt + 4)
    return [pscustomobject]@{
        Magic      = $magic
        ChecksumAt = $checksumAt
        SecurityAt = $securityAt
        CertOffset = $certOffset
        CertSize   = $certSize
    }
}

# SHA-256 of the first $Length bytes with the checksum and the security
# directory entry zeroed. Zeroes those fields in $Bytes itself.
function Get-MaskedSha256([byte[]]$Bytes, $Layout, [long]$Length) {
    if ($Length -le 0 -or $Length -gt $Bytes.Length) { throw "length $Length is outside the file" }
    if ($Layout.SecurityAt + 8 -gt $Length -or $Layout.ChecksumAt + 4 -gt $Length) { throw 'the PE headers are beyond the original length' }
    for ($i = 0; $i -lt 4; $i++) { $Bytes[$Layout.ChecksumAt + $i] = 0 }
    for ($i = 0; $i -lt 8; $i++) { $Bytes[$Layout.SecurityAt + $i] = 0 }
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        return ConvertTo-Hex ($sha.ComputeHash($Bytes, 0, [int]$Length))
    } finally {
        $sha.Dispose()
    }
}

function Get-Sha256([byte[]]$Bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        return ConvertTo-Hex ($sha.ComputeHash($Bytes))
    } finally {
        $sha.Dispose()
    }
}

$TimestampOids = @('1.3.6.1.4.1.311.3.3.1', '1.2.840.113549.1.9.6')  # RFC 3161; legacy countersignature
$NestedSignatureOid = '1.3.6.1.4.1.311.2.4.1'

# What the certificate table holds. Windows can call a file Valid that
# carries a second record, a nested signature or extra bytes in the table,
# so anything but one record with one signer and only timestamps fails.
function Get-CertificateTableCheck([byte[]]$Bytes, [long]$Offset, [long]$Size) {
    $problems = New-Object System.Collections.Generic.List[string]
    $result = [pscustomobject]@{ Problems = $problems; Info = '' }
    try {
        [long]$end = $Offset + $Size
        # Count the WIN_CERTIFICATE records; each starts 8-byte aligned.
        $records = 0
        [long]$first = -1
        [long]$at = $Offset
        while ($at + 8 -le $end) {
            [long]$len = Read-UInt32 $Bytes $at
            if ($len -lt 8 -or $at + $len -gt $end) { break }
            $records++
            if ($first -lt 0) { $first = $len }
            $at += $len + ((8 - ($len % 8)) % 8)
        }
        if ($records -eq 0) { $problems.Add("the certificate table ($Size bytes) holds no record that fits it"); return $result }
        if ($records -gt 1) { $problems.Add("the certificate table holds $records records, not one") }
        $revision = Read-UInt16 $Bytes ($Offset + 4)
        $type = Read-UInt16 $Bytes ($Offset + 6)
        if ($revision -ne 0x0200) { $problems.Add(('the record has revision 0x{0:X4}, not 0x0200' -f $revision)) }
        if ($type -ne 0x0002) { $problems.Add(('the record has type 0x{0:X4}, not PKCS#7 signed data (0x0002)' -f $type)) }
        [long]$tablePad = $Size - $first
        if ($records -eq 1 -and $tablePad -gt 7) { $problems.Add("$tablePad bytes follow the record in the certificate table") }
        if ($tablePad -le 7) {
            for ([long]$i = $Offset + $first; $i -lt $end; $i++) { if ($Bytes[$i] -ne 0) { $problems.Add("non-zero padding byte at $i after the record"); break } }
        }

        # The record's content: one DER SEQUENCE (the PKCS#7), then at most 7 zero bytes.
        [long]$c = $Offset + 8
        [long]$content = $first - 8
        if ($content -lt 2 -or $Bytes[$c] -ne 0x30) { $problems.Add('the record holds no PKCS#7'); return $result }
        [long]$lengthByte = $Bytes[$c + 1]
        [long]$body = 0
        [long]$header = 2
        if ($lengthByte -lt 0x80) {
            $body = $lengthByte
        } elseif ($lengthByte -ge 0x81 -and $lengthByte -le 0x84 -and 2 + ($lengthByte - 0x80) -le $content) {
            $header = 2 + ($lengthByte - 0x80)
            for ([long]$i = $c + 2; $i -lt $c + $header; $i++) { $body = $body * 256 + $Bytes[$i] }
        } else {
            $problems.Add('the PKCS#7 has no definite length'); return $result
        }
        [long]$der = $header + $body
        if ($der -gt $content) { $problems.Add("the PKCS#7 ($der bytes) runs past its record ($content bytes)"); return $result }
        [long]$innerPad = $content - $der
        if ($innerPad -gt 7) { $problems.Add("$innerPad bytes follow the PKCS#7 inside the record") }
        if ($innerPad -le 7) {
            for ([long]$i = $c + $der; $i -lt $c + $content; $i++) { if ($Bytes[$i] -ne 0) { $problems.Add("non-zero byte at $i after the PKCS#7 inside the record"); break } }
        }

        $blob = New-Object byte[] ([int]$der)
        [Array]::Copy($Bytes, [int]$c, $blob, 0, [int]$der)
        Add-Type -AssemblyName System.Security
        $cms = New-Object System.Security.Cryptography.Pkcs.SignedCms
        try {
            $cms.Decode($blob)
        } catch {
            $problems.Add("the PKCS#7 doesn't decode: $($_.Exception.Message)"); return $result
        }
        $signers = $cms.SignerInfos.Count
        if ($signers -ne 1) { $problems.Add("the PKCS#7 has $signers signers, not one") }
        $oids = New-Object System.Collections.Generic.List[string]
        foreach ($signer in $cms.SignerInfos) {
            foreach ($attribute in $signer.UnsignedAttributes) {
                $oid = [string]$attribute.Oid.Value
                $oids.Add($oid)
                if ($oid -eq $NestedSignatureOid) { $problems.Add("a nested signature (unsigned attribute $oid)") } elseif ($TimestampOids -notcontains $oid) { $problems.Add("unsigned attribute $oid is not a timestamp") }
            }
        }
        $oidText = '(none)'
        if ($oids.Count -gt 0) { $oidText = $oids -join ', ' }
        $result.Info = "$records record(s), revision 0x{0:X4}, type 0x{1:X4}; PKCS#7 $der bytes + $innerPad padding in the record, $tablePad padding after it; $signers signer(s); unsigned attributes: $oidText" -f $revision, $type
    } catch {
        $problems.Add("can't parse the certificate table: $($_.Exception.Message)")
    }
    return $result
}

function New-RecordEntry([string]$Full) {
    if (-not [System.IO.File]::Exists($Full)) { throw "missing file: $Full" }
    $bytes = [System.IO.File]::ReadAllBytes($Full)
    $layout = Get-PeLayout $bytes
    if ($layout.CertOffset -ne 0 -or $layout.CertSize -ne 0) { throw "already has a certificate table: $Full" }
    $length = [long]$bytes.Length
    $hash = Get-MaskedSha256 $bytes $layout $length
    return [pscustomobject][ordered]@{ path = $Full; length = $length; maskedSha256 = $hash }
}

function Save-Record([string]$RecordPath, $Entries) {
    $doc = [pscustomobject][ordered]@{ version = 1; files = @($Entries) }
    $json = ConvertTo-Json -InputObject $doc -Depth 5
    [System.IO.File]::WriteAllText((Resolve-FullPath $RecordPath), $json, $Utf8NoBom)
    foreach ($e in $Entries) { Write-Host ('recorded {0}  {1} bytes  masked sha256 {2}' -f $e.path, $e.length, $e.maskedSha256) }
    Write-Host ('{0} file(s) recorded in {1}' -f @($Entries).Count, $RecordPath)
}

function Read-Record([string]$RecordPath) {
    $full = Resolve-FullPath $RecordPath
    if (-not [System.IO.File]::Exists($full)) { throw "missing record: $full" }
    $doc = [System.IO.File]::ReadAllText($full) | ConvertFrom-Json
    if ($null -eq $doc -or $null -eq $doc.PSObject.Properties['files'] -or $null -eq $doc.files) { return }
    foreach ($e in @($doc.files)) {
        if ($null -eq $e -or $null -eq $e.PSObject.Properties['path'] -or $null -eq $e.PSObject.Properties['length'] -or $null -eq $e.PSObject.Properties['maskedSha256']) {
            throw "the record $full has an entry without path, length or maskedSha256"
        }
        $e
    }
}

function Get-OwnFiles([string]$RootFull) {
    $pattern = '^InfoPanel.*\.(exe|dll)$'
    foreach ($f in @(Get-ChildItem -LiteralPath $RootFull -File | Sort-Object Name)) {
        if ($f.Name -match $pattern) { $f.FullName }
    }
    $plugins = Join-Path $RootFull 'plugins'
    if (Test-Path -LiteralPath $plugins -PathType Container) {
        foreach ($d in @(Get-ChildItem -LiteralPath $plugins -Directory | Sort-Object Name)) {
            foreach ($f in @(Get-ChildItem -LiteralPath $d.FullName -File | Sort-Object Name)) {
                if ($f.Name -match $pattern) { $f.FullName }
            }
        }
    }
}

function Write-FilesOutput([string[]]$FullPaths) {
    if ([string]::IsNullOrEmpty($env:GITHUB_OUTPUT)) { return }
    if ([string]::IsNullOrEmpty($env:GITHUB_WORKSPACE)) { throw 'GITHUB_WORKSPACE is not set' }
    $prefix = ([System.IO.Path]::GetFullPath($env:GITHUB_WORKSPACE)).TrimEnd('\', '/') + '\'
    $lines = New-Object System.Collections.Generic.List[string]
    foreach ($p in $FullPaths) {
        if (-not $p.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) { throw "outside GITHUB_WORKSPACE: $p" }
        $rel = $p.Substring($prefix.Length).Replace('\', '/')
        if ($rel -notmatch '^[\x20-\x7E]+$') { throw "not a plain ASCII path: $rel" }
        $lines.Add($rel)
    }
    $delimiter = 'FILES_' + [guid]::NewGuid().ToString('N')
    # LF line ends: the runner keeps a multiline value's own line ends, and
    # the sign action splits the value with bash's read, which would keep a CR.
    $text = "files<<$delimiter`n" + (($lines.ToArray()) -join "`n") + "`n$delimiter`n"
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value $text -NoNewline -Encoding ascii
}

function Invoke-RecordOwn([string]$RootFull, [string]$RecordPath) {
    foreach ($required in @('InfoPanel.exe', 'InfoPanel.dll')) {
        if (-not [System.IO.File]::Exists((Join-Path $RootFull $required))) {
            Write-Failure "$required is missing from $RootFull"
            exit 1
        }
    }
    $paths = @(Get-OwnFiles $RootFull)
    $entries = New-Object System.Collections.Generic.List[object]
    $failed = $false
    foreach ($p in $paths) {
        try {
            $entries.Add((New-RecordEntry $p))
        } catch {
            Write-Failure ("{0}: {1}" -f $p, $_.Exception.Message)
            $failed = $true
        }
    }
    if ($failed) { exit 1 }
    Save-Record $RecordPath $entries.ToArray()
    Write-FilesOutput $paths
    exit 0
}

function Invoke-RecordFile([string]$FileFull, [string]$RecordPath) {
    try {
        $entry = New-RecordEntry $FileFull
    } catch {
        Write-Failure ("{0}: {1}" -f $FileFull, $_.Exception.Message)
        exit 1
    }
    Save-Record $RecordPath @($entry)
    exit 0
}

function Invoke-Verify([string]$RecordPath, [string]$OtherPath) {
    $recordPaths = @($RecordPath)
    if (-not [string]::IsNullOrEmpty($OtherPath)) { $recordPaths += $OtherPath }
    $entries = @()
    foreach ($r in $recordPaths) {
        try {
            $these = @(Read-Record $r)
        } catch {
            Write-Failure "can't read the record: $($_.Exception.Message)"
            exit 1
        }
        if ($these.Count -eq 0) {
            Write-Failure "the record $r lists no files"
            exit 1
        }
        $entries += $these
    }

    $rows = New-Object System.Collections.Generic.List[object]
    foreach ($e in $entries) {
        $path = [string]$e.path
        $row = [pscustomobject][ordered]@{
            File       = Get-DisplayPath $path
            Status     = '-'
            Signer     = '-'
            Issuer     = '-'
            Thumbprint = $null
            Timestamp  = '-'
            SameBytes  = 'no'
            Sha256     = '-'
            Reasons    = (New-Object System.Collections.Generic.List[string])
        }
        try {
            [long]$original = $e.length
            $expected = [string]$e.maskedSha256
            if ($original -le 0) { throw "recorded length $original" }
            if (-not [System.IO.File]::Exists($path)) { throw 'missing file' }
            $bytes = [System.IO.File]::ReadAllBytes($path)
            $row.Sha256 = Get-Sha256 $bytes
            $layout = Get-PeLayout $bytes
            [long]$length = $bytes.Length
            [long]$offset = $layout.CertOffset
            [long]$size = $layout.CertSize
            $same = $true
            if ($size -le 0) {
                $row.Reasons.Add('no certificate table'); $same = $false
            } elseif ($offset -lt $original -or $offset -ge $original + 8) {
                $row.Reasons.Add("certificate table at $offset, original length $original"); $same = $false
            } elseif ($offset + $size -ne $length) {
                $row.Reasons.Add("certificate table ends at $($offset + $size), file length $length"); $same = $false
            } else {
                for ([long]$i = $original; $i -lt $offset; $i++) {
                    if ($bytes[$i] -ne 0) { $row.Reasons.Add("non-zero byte at $i before the certificate table"); $same = $false; break }
                }
            }
            if ($same) {
                $actual = Get-MaskedSha256 $bytes $layout $original
                if ($actual -ne $expected) { $row.Reasons.Add('the content differs from the recorded original'); $same = $false }
            }
            if ($same) { $row.SameBytes = 'yes' }
            if ($size -gt 0 -and $offset -ge 0 -and $offset + $size -le $length) {
                $certCheck = Get-CertificateTableCheck $bytes $offset $size
                foreach ($p in $certCheck.Problems) { $row.Reasons.Add($p) }
                if ($certCheck.Info) { Write-Host ('{0}: certificate table: {1}' -f $row.File, $certCheck.Info) }
            }
            $bytes = $null

            $sig = Get-AuthenticodeSignature -LiteralPath $path
            $row.Status = [string]$sig.Status
            if ($sig.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
                $row.Reasons.Add("status $($sig.Status): $($sig.StatusMessage)")
            }
            if ($null -ne $sig.SignerCertificate) {
                $row.Signer = $sig.SignerCertificate.Subject
                $row.Issuer = $sig.SignerCertificate.Issuer
                $row.Thumbprint = $sig.SignerCertificate.Thumbprint
            } else {
                $row.Reasons.Add('no signer certificate')
            }
            if ($null -ne $sig.TimeStamperCertificate) {
                $row.Timestamp = $sig.TimeStamperCertificate.Subject
            } else {
                $row.Reasons.Add('no timestamp')
            }
        } catch {
            $row.Reasons.Add("can't check: $($_.Exception.Message)")
        }
        $rows.Add($row)
    }

    $thumbprints = @($rows | Where-Object { $null -ne $_.Thumbprint } | ForEach-Object { $_.Thumbprint } | Sort-Object -Unique)
    if ($thumbprints.Count -gt 1) {
        foreach ($row in $rows) { $row.Reasons.Add("signers differ across the records ($($thumbprints -join ', '))") }
    }

    $table = $rows | Select-Object File, Status, Signer, Issuer, Thumbprint, Timestamp, SameBytes, Sha256
    Write-Host ($table | Format-Table -AutoSize | Out-String -Width 4096).TrimEnd()
    $failed = $false
    foreach ($row in $rows) {
        foreach ($reason in $row.Reasons) { Write-Failure ("{0}: {1}" -f $row.File, $reason); $failed = $true }
    }

    $md = New-Object System.Text.StringBuilder
    [void]$md.AppendLine("### Signature check: $(($recordPaths | ForEach-Object { [System.IO.Path]::GetFileName($_) }) -join ' + ')")
    [void]$md.AppendLine('')
    [void]$md.AppendLine('| File | Status | Signer | Issuer | Thumbprint | Timestamp authority | Same bytes | SHA-256 (signed) |')
    [void]$md.AppendLine('|---|---|---|---|---|---|---|---|')
    foreach ($row in $rows) {
        $cells = @($row.File, $row.Status, $row.Signer, $row.Issuer, $row.Thumbprint, $row.Timestamp, $row.SameBytes, $row.Sha256) | ForEach-Object { ConvertTo-MarkdownCell $_ }
        [void]$md.AppendLine('| ' + ($cells -join ' | ') + ' |')
    }
    [void]$md.AppendLine('')
    if ($failed) {
        [void]$md.AppendLine('**Failed:**')
        foreach ($row in $rows) { foreach ($reason in $row.Reasons) { [void]$md.AppendLine('- ' + (ConvertTo-MarkdownCell ("{0}: {1}" -f $row.File, $reason))) } }
    } else {
        [void]$md.AppendLine("All $($rows.Count) file(s) passed.")
    }
    [void]$md.AppendLine('')
    Add-Summary $md.ToString()

    if ($failed) { exit 1 }
    Write-Host "All $($rows.Count) file(s) passed: same bytes, Valid, timestamped, one signer, one signature in one record."
    exit 0
}

function Get-SignatureSafe([string]$Path) {
    try {
        return Get-AuthenticodeSignature -LiteralPath $Path
    } catch {
        return $null
    }
}

function Invoke-List([string]$RootFull, [string]$FileFull) {
    $notValid = New-Object System.Collections.Generic.List[object]
    $validCount = 0
    $targets = New-Object System.Collections.Generic.List[object]
    foreach ($f in @(Get-ChildItem -LiteralPath $RootFull -Recurse -File | Where-Object { $_.Extension -eq '.exe' -or $_.Extension -eq '.dll' } | Sort-Object FullName)) {
        $targets.Add([pscustomobject]@{ Full = $f.FullName; Name = $f.FullName.Substring($RootFull.TrimEnd('\').Length + 1); Size = $f.Length })
    }
    if (-not [string]::IsNullOrEmpty($FileFull)) {
        $size = $null
        if ([System.IO.File]::Exists($FileFull)) { $size = (Get-Item -LiteralPath $FileFull).Length }
        $targets.Add([pscustomobject]@{ Full = $FileFull; Name = (Get-DisplayPath $FileFull); Size = $size })
    }

    $exeSigner = '(missing)'
    $fileSigner = '(none given)'
    $mainExe = Join-Path $RootFull 'InfoPanel.exe'
    foreach ($t in $targets) {
        $status = 'Missing'
        $signer = '(missing)'
        if ([System.IO.File]::Exists($t.Full)) {
            $sig = Get-SignatureSafe $t.Full
            if ($null -eq $sig) {
                $status = 'Error'
                $signer = '(unreadable)'
            } else {
                $status = [string]$sig.Status
                if ($null -ne $sig.SignerCertificate) { $signer = $sig.SignerCertificate.Subject } else { $signer = '(not signed)' }
            }
        }
        if ($t.Full -eq $mainExe) { $exeSigner = $signer }
        if (-not [string]::IsNullOrEmpty($FileFull) -and $t.Full -eq $FileFull) { $fileSigner = $signer }
        if ($status -eq 'Valid') {
            $validCount++
        } else {
            $notValid.Add([pscustomobject][ordered]@{ File = $t.Name; Status = $status; Size = $t.Size })
        }
    }

    Write-Host "Files without a valid signature under $RootFull$(if ($FileFull) { " and $FileFull" }):"
    if ($notValid.Count -gt 0) {
        Write-Host ($notValid | Format-Table -AutoSize | Out-String -Width 4096).TrimEnd()
    } else {
        Write-Host '(none)'
    }
    Write-Host "Valid: $validCount; not Valid: $($notValid.Count)"
    Write-Host "InfoPanel.exe signer: $exeSigner"
    if (-not [string]::IsNullOrEmpty($FileFull)) { Write-Host "$([System.IO.Path]::GetFileName($FileFull)) signer: $fileSigner" }

    $md = New-Object System.Text.StringBuilder
    [void]$md.AppendLine('### Files without a valid signature')
    [void]$md.AppendLine('')
    [void]$md.AppendLine("Valid: $validCount; not Valid: $($notValid.Count).")
    [void]$md.AppendLine('')
    [void]$md.AppendLine('- InfoPanel.exe signer: ' + (ConvertTo-MarkdownCell $exeSigner))
    if (-not [string]::IsNullOrEmpty($FileFull)) {
        [void]$md.AppendLine('- ' + [System.IO.Path]::GetFileName($FileFull) + ' signer: ' + (ConvertTo-MarkdownCell $fileSigner))
    }
    [void]$md.AppendLine('')
    if ($notValid.Count -gt 0) {
        [void]$md.AppendLine('| File | Status | Size |')
        [void]$md.AppendLine('|---|---|---|')
        foreach ($n in $notValid) {
            [void]$md.AppendLine('| ' + (ConvertTo-MarkdownCell $n.File) + ' | ' + (ConvertTo-MarkdownCell $n.Status) + ' | ' + (ConvertTo-MarkdownCell $n.Size) + ' |')
        }
        [void]$md.AppendLine('')
    }
    Add-Summary $md.ToString()
    exit 0
}

switch ($Mode) {
    'RecordOwn' {
        if ([string]::IsNullOrEmpty($Root) -or [string]::IsNullOrEmpty($Record)) { Exit-Usage 'RecordOwn needs -Root and -Record' }
        $rootFull = Resolve-FullPath $Root
        if (-not [System.IO.Directory]::Exists($rootFull)) { Exit-Usage "no such folder: $rootFull" }
        try {
            Invoke-RecordOwn $rootFull $Record
        } catch {
            Write-Failure "RecordOwn: $($_.Exception.Message)"
            exit 1
        }
    }
    'RecordFile' {
        if ([string]::IsNullOrEmpty($File) -or [string]::IsNullOrEmpty($Record)) { Exit-Usage 'RecordFile needs -File and -Record' }
        try {
            Invoke-RecordFile (Resolve-FullPath $File) $Record
        } catch {
            Write-Failure "RecordFile: $($_.Exception.Message)"
            exit 1
        }
    }
    'Verify' {
        if ([string]::IsNullOrEmpty($Record)) { Exit-Usage 'Verify needs -Record' }
        try {
            Invoke-Verify $Record $SameSignerAs
        } catch {
            Write-Failure "Verify: $($_.Exception.Message)"
            exit 1
        }
    }
    'List' {
        if ([string]::IsNullOrEmpty($Root)) { Exit-Usage 'List needs -Root' }
        $rootFull = Resolve-FullPath $Root
        if (-not [System.IO.Directory]::Exists($rootFull)) { Exit-Usage "no such folder: $rootFull" }
        $fileFull = ''
        if (-not [string]::IsNullOrEmpty($File)) { $fileFull = Resolve-FullPath $File }
        try {
            Invoke-List $rootFull $fileFull
        } catch {
            Write-Host "::warning::List: $($_.Exception.Message)"
            exit 0
        }
    }
    default {
        Exit-Usage 'set -Mode to RecordOwn, RecordFile, Verify or List'
    }
}
